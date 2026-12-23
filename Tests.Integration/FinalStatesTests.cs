using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Konačna stanja (zadatak 5.2, prd.md 5.5): po jedna narudžba za svaki razlog koji se može izazvati bez
/// oluje, kroz Client, pa checker poslije svih. Zato je sve u jednom testu. MissedDeparture se na klasteru ne
/// može pouzdano izazvati, pa ga provjerava 5.1. Client prima samo user0–user10, pa test koristi user0 (nema
/// dovoljno sredstava) i user10, i prvo poziva idempotentan seed (db.md 12). Nijedna narudžba nije isporučena,
/// pa test ne troši račune i može se ponavljati na istoj instalaciji. Na kraju se nad istim narudžbama provjerava
/// i ruta <c>/api/admin/metrics</c> (zadatak 7.1).
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "5.2")]
[Trait("Zadatak", "7.1")]
public sealed class FinalStatesTests
{
    private const string PoorUserId = "user0";
    private const string UserId = "user10";

    private static readonly Uri BaseAddress = new("http://localhost:8080");

    // Odredište iz primjera u db.md 10: zona 0, ruta 3-2, 4-2, 4-3.
    private static readonly Sector Destination = new(4, 3);
    private const int Zone = 0;

    /// <summary>Prvi sektor rute do (4, 3), koji se zatvara za NoSlot.</summary>
    private static readonly Sector ClosedSector = new(3, 2);
    private const int ClosureSlots = 10;

    /// <summary>Po jedno odredište na d = 1 za svaki dron zone 0, pa se narudžbe ne takmiče za slot.</summary>
    private static readonly Sector[] HolderDestinations = [new(1, 2), new(2, 1), new(2, 3)];

    /// <summary>Koliko tekućeg slota mora preostati da zatvaranje i sva 3 pokušaja rezervacije stanu u njega.</summary>
    private static readonly TimeSpan MinimumSlotRemainder = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan FinalTimeout = TimeSpan.FromSeconds(90);

    private static readonly OrderStatus[] FinalStatuses =
        [OrderStatus.Delivered, OrderStatus.Rejected, OrderStatus.Cancelled, OrderStatus.Refunded];

    private readonly Proxies _proxies = new(Cluster.CallTimeout, Cluster.Endpoint);
    private readonly ISlotClock _clock = Cluster.SlotClock();

    [Fact]
    public async Task EveryReasonWithoutStormEndsInExpectedStateAndCheckerFindsNoViolations()
    {
        using var poor = NewClient();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(() => poor.PostAsync("/api/admin/seed", null))).StatusCode);
        await SignInAsync(poor, PoorUserId);
        using var client = NewClient();
        await SignInAsync(client, UserId);

        var state = await JsonOf(await SendAsync(() => client.GetAsync("/api/admin/state")));
        Assert.True(state.GetProperty("testMode").GetBoolean(),
            "Test traži testni režim: .\\skripte\\deploy.ps1 -SlotSeconds 5 -TestMode.");
        await WaitForAllDronesFreeAsync();
        var startedAt = _clock.UtcNow;

        await AssertFinalAsync(poor, await OrderAsync(poor, Destination), OrderStatus.Rejected, StopReason.InsufficientFunds);

        for (var step = Reasons.MinFailStep; step <= Reasons.MaxFailStep; step++)
        {
            var orderId = await OrderAsync(client, Destination, ("X-Fail-Step", step));
            await AssertFinalAsync(client, orderId, OrderStatus.Rejected, StopReason.TestFailure, step);
        }

        await NoDroneThenUserCancelledAsync(client);
        await NoSlotAsync(client);

        await AssertNoViolationsAsync();
        await AssertMetricsAsync(client, startedAt);
    }

    /// <summary>
    /// Metrike od početka testa: bar po jedna odbijena za InsufficientFunds, NoDrone i NoSlot, po jedna za svaki
    /// testni otkaz i tri otkazane.
    /// </summary>
    private static async Task AssertMetricsAsync(HttpClient client, DateTime from)
    {
        var response = await SendAsync(() => client.GetAsync($"/api/admin/metrics?from={from:o}"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var metrics = await JsonOf(response);

        Assert.Equal(Cluster.SlotSeconds, metrics.GetProperty("slotSeconds").GetInt32());
        Assert.Equal(from, metrics.GetProperty("from").GetDateTime());
        Assert.Equal(JsonValueKind.Null, metrics.GetProperty("to").ValueKind);

        var rejected = metrics.GetProperty("rejectedByReason");
        foreach (var reason in new[] { StopReason.InsufficientFunds, StopReason.NoDrone, StopReason.NoSlot })
        {
            Assert.True(rejected.TryGetProperty(reason.ToString(), out var count) && count.GetInt32() >= 1,
                $"Nema odbijene narudžbe sa razlogom {reason}: {metrics}");
        }

        Assert.True(rejected.GetProperty(nameof(StopReason.TestFailure)).GetInt32() >= Reasons.MaxFailStep, metrics.ToString());
        Assert.True(metrics.GetProperty("cancelled").GetInt32() >= HolderDestinations.Length, metrics.ToString());
        Assert.Equal(0, metrics.GetProperty("active").GetInt32());
        Assert.True(metrics.GetProperty("p95Ms").GetDouble() > 0, metrics.ToString());
        Assert.True(metrics.GetProperty("throughputPerMinute").GetDouble() > 0, metrics.ToString());
    }

    /// <summary>
    /// Tri narudžbe drže sva 3 drona zone, pa je četvrta odbijena sa NoDrone. Zatim se te tri otkazuju u
    /// WaitingTakeoff. Polazak im je pomjeren za 10 slotova, pa ne polete prije otkazivanja.
    /// </summary>
    private async Task NoDroneThenUserCancelledAsync(HttpClient client)
    {
        await WaitForAllDronesFreeAsync();
        var holders = new List<string>();
        foreach (var destination in HolderDestinations)
            holders.Add(await OrderAsync(client, destination, ("X-Departure-Delay-Slots", StartRequest.MaxDepartureDelaySlots)));
        foreach (var orderId in holders)
            await Cluster.WaitUntilAsync(async () => (await SagaAsync(orderId))?.State == SagaState.WaitingTakeoff,
                $"saga {orderId} je u WaitingTakeoff");
        Assert.All((await ZoneSnapshotAsync()).Drones, drone => Assert.Equal(DroneStatus.Assigned, drone.Status));

        await AssertFinalAsync(client, await OrderAsync(client, Destination), OrderStatus.Rejected, StopReason.NoDrone);

        foreach (var orderId in holders)
        {
            Assert.Equal(SagaState.WaitingTakeoff, (await SagaAsync(orderId))!.State);
            var cancel = new HttpRequestMessage(HttpMethod.Post, $"/api/orders/{orderId}/cancel");
            cancel.Headers.Add("Idempotency-Key", NewKey());
            Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(cancel)).StatusCode);
            await AssertFinalAsync(client, orderId, OrderStatus.Cancelled, StopReason.UserCancelled);
        }
    }

    /// <summary>
    /// Sva 3 pokušaja (s0, s0 + 1 i s0 + 2) nailaze na zatvoren prvi sektor rute. Na kraju se čeka istek
    /// zatvaranja, i kada provjera ne uspije, jer sektor koriste i drugi testovi.
    /// </summary>
    private async Task NoSlotAsync(HttpClient client)
    {
        await WaitForAllDronesFreeAsync();
        await WaitForEarlySlotAsync();

        var sectorId = Keys.SectorId(ClosedSector);
        var request = new CloseSectorRequest { ClosureId = "test-" + NewKey(), SectorId = sectorId, Slots = ClosureSlots };
        var closure = await Cluster.RetryAsync(() => _proxies.Airspace<IAirspaceService>(PartitionKeyHelper.ForSector(sectorId))
            .CloseSectorAsync(request, CancellationToken.None));
        try
        {
            Assert.Equal(0, closure.AffectedOrders);

            var orderId = await OrderAsync(client, Destination);
            await AssertFinalAsync(client, orderId, OrderStatus.Rejected, StopReason.NoSlot);

            var failed = (await SagaAsync(orderId))!.FailedAttempts;
            Assert.Equal(new[] { 1, 2, 3 }, failed.Select(f => f.Attempt));
            Assert.All(failed, f => Assert.Equal(
                (sectorId, ReserveOutcome.Closed, request.ClosureId), (f.SectorId, f.Cause, f.ClosureId)));
        }
        finally
        {
            var wait = _clock.SlotStart(closure.ToSlot + 1) - _clock.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait);
        }
    }

    /// <summary>Čeka konačno stanje kroz GET <c>/api/orders/{id}</c> i provjerava status, razlog i tekst razloga.</summary>
    private static async Task AssertFinalAsync(
        HttpClient client, string orderId, OrderStatus status, StopReason reason, int? failedStep = null)
    {
        JsonElement order = default;
        await Cluster.WaitUntilAsync(async () =>
        {
            var response = await client.GetAsync($"/api/orders/{orderId}");
            if (response.StatusCode != HttpStatusCode.OK)
                return false;
            order = await JsonOf(response);
            return FinalStatuses.Contains(Enum.Parse<OrderStatus>(order.GetProperty("status").GetString()!));
        }, $"narudžba {orderId} je u konačnom stanju", FinalTimeout);

        Assert.Equal(
            (status.ToString(), reason.ToString(), Reasons.Text(reason, failedStep)),
            (order.GetProperty("status").GetString(), order.GetProperty("reason").GetString(), order.GetProperty("reasonText").GetString()));
    }

    /// <summary>
    /// Checker kada nema aktivnih saga: rezultat je konačan i nema kršenja. Kao u trci iz 5.3, testovi iz
    /// cjeline 3 na istoj instalaciji ostavljaju rezervacije bez sage, pa se provjeravaju svi računi iz
    /// seed-a, sve njihove narudžbe i svi dronovi.
    /// </summary>
    private async Task AssertNoViolationsAsync()
    {
        await Cluster.WaitUntilAsync(async () => (await SnapshotAsync()).ActiveSagaCount == 0, "nema aktivnih saga", FinalTimeout);
        var result = InvariantChecker.Check(SeedUsersSnapshot(await SnapshotAsync()));
        Assert.True(result.IsFinal, "Rezultat checker-a nije konačan.");
        Assert.True(result.Violations.Length == 0,
            "Checker je prijavio kršenja:\n" + string.Join("\n", result.Violations.Select(v => $"{v.Rule} {v.Subject}: {v.Details}")));
    }

    /// <summary>Dio snimka koji pripada korisnicima iz seed-a. Ključ u <c>releases</c> počinje orderId-jem.</summary>
    private static SystemSnapshot SeedUsersSnapshot(SystemSnapshot snapshot)
    {
        var users = World.UserIds.ToHashSet(StringComparer.Ordinal);
        var userOrders = snapshot.Orders.Where(o => users.Contains(o.UserId)).ToArray();
        var userSagas = snapshot.Sagas.Where(s => users.Contains(s.UserId)).ToArray();
        var orders = userOrders.Select(o => o.OrderId).Concat(userSagas.Select(s => s.OrderId)).ToHashSet(StringComparer.Ordinal);

        return snapshot with
        {
            Accounts = snapshot.Accounts.Where(a => users.Contains(a.UserId)).ToArray(),
            Orders = userOrders,
            Ledger = snapshot.Ledger.Where(e => users.Contains(e.UserId)).ToArray(),
            Assignments = snapshot.Assignments.Where(a => orders.Contains(a.OrderId)).ToArray(),
            Flights = snapshot.Flights.Where(f => orders.Contains(f.OrderId)).ToArray(),
            Slots = snapshot.Slots.Where(c => c.OrderId is { } orderId && orders.Contains(orderId)).ToArray(),
            Releases = snapshot.Releases.Where(r => orders.Contains(r.Key.Split('|')[0])).ToArray(),
            Sagas = userSagas,
        };
    }

    /// <summary>Čeka slot kojem je preostalo bar <see cref="MinimumSlotRemainder"/>.</summary>
    private async Task WaitForEarlySlotAsync()
    {
        while (true)
        {
            var remainder = _clock.SlotStart(_clock.CurrentSlot + 1) - _clock.UtcNow;
            if (remainder >= MinimumSlotRemainder)
                return;
            if (remainder > TimeSpan.Zero)
                await Task.Delay(remainder);
        }
    }

    private Task WaitForAllDronesFreeAsync() =>
        Cluster.WaitUntilAsync(async () =>
        {
            var drones = (await ZoneSnapshotAsync()).Drones;
            return drones.Length == World.DronesPerBase && drones.All(d => d.Status == DroneStatus.Free);
        }, $"sva 3 drona zone {Zone} su slobodna", FinalTimeout);

    private Task<DroneServiceSnapshot> ZoneSnapshotAsync() =>
        Cluster.RetryAsync(() => _proxies.DroneZone<IDroneService>(Keys.ZoneId(Zone)).GetSnapshotAsync(CancellationToken.None));

    private Task<SagaView?> SagaAsync(string orderId) =>
        Cluster.RetryAsync(() => _proxies.Orchestrator<IDeliveryOrchestrator>(PartitionKeyHelper.ForOrder(orderId))
            .GetSagaForAdminAsync(orderId, CancellationToken.None));

    private Task<SystemSnapshot> SnapshotAsync() =>
        Cluster.RetryAsync(() => new SnapshotCollector(_proxies, _clock).CollectAsync(CancellationToken.None));

    private static HttpClient NewClient() =>
        new(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = BaseAddress };

    private static async Task SignInAsync(HttpClient client, string userId) =>
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/session", new { userId })).StatusCode);

    private static string NewKey() => Guid.NewGuid().ToString("N");

    /// <summary>Narudžba kroz Client sa novim ključem i, po potrebi, testnim zaglavljem; vraća orderId.</summary>
    private static async Task<string> OrderAsync(HttpClient client, Sector destination, (string Name, int Value)? header = null)
    {
        var key = NewKey();
        var response = await SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { x = destination.X, y = destination.Y }), Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("Idempotency-Key", key);
            if (header is { } test)
                request.Headers.Add(test.Name, test.Value.ToString());
            return client.SendAsync(request);
        });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await JsonOf(response)).GetProperty("orderId").GetString()!;
    }

    /// <summary>
    /// Poslije 503 šalje isti zahtjev ponovo, kao korisnik (tech.md 3): prvi pozivi poslije instalacije mogu
    /// trajati duže od <c>CallTimeoutMs</c>. Posljednji odgovor se vraća i kada je 503.
    /// </summary>
    private static async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> send)
    {
        var elapsed = Stopwatch.StartNew();
        var response = await send();
        while (response.StatusCode == HttpStatusCode.ServiceUnavailable && elapsed.Elapsed < Cluster.RecoveryTimeout)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            response = await send();
        }

        return response;
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
}
