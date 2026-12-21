using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Osnovni tok, O1 (zadatak 4.7, prd.md 9): narudžbe korisnika iz seed-a kroz Client, kao iz forme, pa
/// checker nad snimkom iz <see cref="SnapshotCollector"/>. Test traži čistu instalaciju poslije
/// <c>seed.ps1</c>, jer provjerava tačna stanja računa user0–user3 i koristi sva tri drona zone 0. Zato ima
/// oznaku <c>Category=CleanInstall</c> i pokreće se posebno (tech.md 11.2):
/// <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>, <c>.\skripte\seed.ps1</c>, pa
/// <c>dotnet test Tests.Integration --filter Category=CleanInstall</c>.
/// </summary>
[Trait("Zadatak", "4.7")]
[Trait("Category", "CleanInstall")]
public sealed class BasicFlowCleanInstallTests
{
    private static readonly Uri BaseAddress = new("http://localhost:8080");

    // Odredište iz primjera u db.md 10: ruta 3-2, 4-2, 4-3 iz baze zone 0, d = 3, cijena 390 centi.
    private static readonly Sector Destination = new(4, 3);
    private const long Price = 390;

    /// <summary>Najduže čekanje na isporuku: s0 je najviše 3 slota poslije narudžbe, a let traje d slotova.</summary>
    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(90);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    private readonly Proxies _proxies = new(Cluster.CallTimeout, Cluster.Endpoint);
    private readonly ISlotClock _clock = Cluster.SlotClock();
    private readonly string[] _route = RoutePlanner.Plan(Destination).Plan!.SectorIds();

    [Fact]
    public async Task CleanInstallAfterSeed_OrdersAreDeliveredOrRejectedAndCheckerFindsNoViolations()
    {
        Assert.Equal(Price, RoutePlanner.Plan(Destination).Plan!.PriceCents);
        AssertSeededCleanState(await SnapshotAsync());

        // user0 ima 1 €: narudžba je odbijena zbog nedovoljno sredstava, a račun ostaje 100 / 0.
        using var user0 = await SignedInAsync("user0");
        var rejectedId = await OrderAsync(user0);
        var rejected = await WaitForOrderAsync(rejectedId, OrderStatus.Rejected);
        Assert.Equal(StopReason.InsufficientFunds, rejected.Reason);
        AssertAccount(await SnapshotAsync(), "user0", 100, 0);

        // user1 za (4, 3): isporučena narudžba, a račun je 9610 / 0, kao red 6 u db.md 10.
        using var user1 = await SignedInAsync("user1");
        var deliveredId = await OrderAsync(user1);
        var delivered = await WaitForOrderAsync(deliveredId, OrderStatus.Delivered);
        Assert.Equal(Price, delivered.PriceCents);
        Assert.Null(delivered.Reason);

        var afterDelivery = await SnapshotAsync();
        AssertAccount(afterDelivery, "user1", 9610, 0);
        var flight = Assert.Single(afterDelivery.Flights, f => f.OrderId == deliveredId);
        var departureSlot = flight.DepartureSlot;
        Assert.Equal(departureSlot, delivered.DepartureSlot);
        Assert.Equal(FlightState.Delivered, flight.State);
        Assert.Equal(
            _route.Select((sectorId, i) => new SectorPass { SectorId = sectorId, Slot = FlightMath.SectorSlot(departureSlot, i + 1) }),
            flight.Visited);

        // Dron je ponovo Free na početku slota s0 + 2d (prd.md 4).
        var freeAtSlot = departureSlot + 2L * _route.Length;
        Assert.Equal(freeAtSlot, await WaitUntilFreeAsync(flight.DroneId, freeAtSlot));

        // Tri istovremene narudžbe za isto odredište: prva polazi u s0, a ostale, poslije zauzetih parova,
        // u s0 + 1 i s0 + 2 (tech.md 5.2). Sve tri su isporučene, svaka svojim dronom.
        using var user2 = await SignedInAsync("user2");
        using var user3 = await SignedInAsync("user3");
        var concurrentIds = await Task.WhenAll(new[] { user1, user2, user3 }.Select(client => Task.Run(() => OrderAsync(client))));
        var concurrent = await Task.WhenAll(concurrentIds.Select(id => WaitForOrderAsync(id, OrderStatus.Delivered)));

        var departures = concurrent.Select(o => o.DepartureSlot!.Value).Order().ToArray();
        var firstDeparture = departures[0];
        Assert.Equal(new[] { firstDeparture, firstDeparture + 1, firstDeparture + 2 }, departures);

        var afterConcurrent = await SnapshotAsync();
        var drones = concurrentIds.Select(id => Assert.Single(afterConcurrent.Flights, f => f.OrderId == id).DroneId).ToArray();
        Assert.Equal(3, drones.Distinct().Count());
        AssertAccount(afterConcurrent, "user1", 9610 - Price, 0);
        AssertAccount(afterConcurrent, "user2", 9610, 0);
        AssertAccount(afterConcurrent, "user3", 9610, 0);
        AssertAccount(afterConcurrent, "user0", 100, 0);

        // Checker nad snimkom poslije toga: rezultat je konačan i nema kršenja.
        await Cluster.WaitUntilAsync(async () => (await SnapshotAsync()).ActiveSagaCount == 0, "nema aktivnih saga");
        var result = InvariantChecker.Check(await SnapshotAsync());
        Assert.True(result.IsFinal, "Rezultat checker-a nije konačan.");
        Assert.True(result.Violations.Length == 0,
            "Checker je prijavio kršenja:\n" + string.Join("\n", result.Violations.Select(v => $"{v.Rule} {v.Subject}: {v.Details}")));
    }

    /// <summary>Stanje poslije seed-a na čistoj instalaciji (O1, prvi kriterijum).</summary>
    private static void AssertSeededCleanState(SystemSnapshot snapshot)
    {
        const string Hint = "Test traži čistu instalaciju poslije seed.ps1 (deploy.ps1 -SlotSeconds 5 -TestMode, pa seed.ps1).";
        Assert.True(snapshot.Orders.Length == 0 && snapshot.Sagas.Length == 0, Hint + " Narudžbe već postoje.");
        Assert.True(
            snapshot.Accounts.Select(a => a.UserId).Order(StringComparer.Ordinal).SequenceEqual(World.UserIds.Order(StringComparer.Ordinal)),
            Hint + " Računi nisu tačno user0–user10.");
        foreach (var userId in World.UserIds)
            AssertAccount(snapshot, userId, World.InitialBalanceOf(userId), 0);
        Assert.Equal(12, snapshot.Drones.Length);
        Assert.All(snapshot.Drones, d => Assert.Equal(DroneStatus.Free, d.Status));
    }

    private static void AssertAccount(SystemSnapshot snapshot, string userId, long balanceCents, long heldCents)
    {
        var account = Assert.Single(snapshot.Accounts, a => a.UserId == userId);
        Assert.Equal((balanceCents, heldCents), (account.BalanceCents, account.HeldCents));
    }

    /// <summary>Čeka da narudžba dođe do konačnog stanja i provjerava da je to očekivano.</summary>
    private async Task<Order> WaitForOrderAsync(string orderId, OrderStatus expected)
    {
        Order? order = null;
        await Cluster.WaitUntilAsync(async () =>
        {
            order = (await SnapshotAsync()).Orders.SingleOrDefault(o => o.OrderId == orderId);
            return order?.Status is OrderStatus.Delivered or OrderStatus.Rejected or OrderStatus.Cancelled or OrderStatus.Refunded;
        }, $"narudžba {orderId} je u konačnom stanju", DeliveryTimeout);

        Assert.True(order!.Status == expected,
            $"Narudžba {orderId} je {order.Status} sa razlogom {order.Reason}, a očekuje se {expected}.");
        return order;
    }

    /// <summary>
    /// Čita dron dok ne postane Free i vraća slot poslije prvog čitanja u kojem je Free. Oslobađanje
    /// prije FreeAtSlot daje manji slot, a zakašnjelo veći.
    /// </summary>
    private async Task<long> WaitUntilFreeAsync(string droneId, long freeAtSlot)
    {
        var deadline = _clock.SlotStart(freeAtSlot + 1) + Cluster.RecoveryTimeout;
        while (_clock.UtcNow < deadline)
        {
            var drone = Assert.Single((await SnapshotAsync()).Drones, d => d.DroneId == droneId);
            if (drone.Status == DroneStatus.Free)
                return _clock.CurrentSlot;

            Assert.Equal(DroneStatus.Returning, drone.Status);
            Assert.Equal(freeAtSlot, drone.FreeAtSlot);
            await Task.Delay(PollInterval);
        }

        throw new TimeoutException($"Dron {droneId} nije postao slobodan.");
    }

    private Task<SystemSnapshot> SnapshotAsync() =>
        Cluster.RetryAsync(() => new SnapshotCollector(_proxies, _clock).CollectAsync(CancellationToken.None));

    private static async Task<HttpClient> SignedInAsync(string userId)
    {
        var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = BaseAddress };
        var response = await client.PostAsJsonAsync("/api/session", new { userId });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return client;
    }

    /// <summary>Narudžba za (4, 3) sa novim Idempotency-Key, kao iz forme (tech.md 3). Vraća orderId.</summary>
    private static async Task<string> OrderAsync(HttpClient client)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { x = Destination.X, y = Destination.Y }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        return body.GetProperty("orderId").GetString()!;
    }
}
