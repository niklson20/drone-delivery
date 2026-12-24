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
/// Otkazivanje (zadatak 5.3, db.md 7, tech.md 3 i 6.2): POST <c>/api/orders/{id}/cancel</c> i trka sa
/// polijetanjem. Client prima samo korisnike user0–user10, pa testovi rute koriste njih i prvo pozivaju
/// idempotentan seed (db.md 12); trka ima svoje korisnike. Sagu sa testnim poljima (<c>DepartureDelaySlots</c>, <c>ReserveDelayMs</c>)
/// testovi pokreću direktno preko orkestratora, jer zaglavlja u Client-u dolaze tek u 5.4. Otkazivanje
/// ide kroz Client u svim testovima osim trke. Svaki test čeka kraj svojih saga i slobodne dronove, pa ne ometa ostale testove.
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "5.3")]
public sealed class OrderCancelTests
{
    private static readonly Uri BaseAddress = new("http://localhost:8080");

    // Odredište iz primjera u db.md 10: zona 0, d = 3, cijena 390 centi.
    private static readonly Sector Destination = new(4, 3);
    private const int DestinationZone = 0;

    /// <summary>Pauza prije svakog para osim prvog: saga sekundama ostaje u Reserving.</summary>
    private const int ReserveDelayMs = 3000;

    /// <summary>Trka: po 9 narudžbi za svaki od 12 dronova, ukupno 108.</summary>
    private const int RaceOrdersPerDrone = 9;
    private const int MinRaceOrders = 100;
    private const int MinEachOutcome = 10;

    /// <summary>Otkazivanje se šalje od 300 ms prije do 300 ms poslije početka slota s0.</summary>
    private const int RaceWindowMs = 300;

    private static readonly TimeSpan FinalTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan StatePoll = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(200);

    private static readonly OrderStatus[] FinalStatuses =
        [OrderStatus.Delivered, OrderStatus.Rejected, OrderStatus.Cancelled, OrderStatus.Refunded];

    private readonly Proxies _proxies = new(Cluster.CallTimeout, Cluster.Endpoint);
    private readonly ISlotClock _clock = Cluster.SlotClock();

    [Fact]
    public async Task CancelInWaitingTakeoffRefundsAndReleasesEverything()
    {
        const string userId = "user4";
        await SeedAsync();
        await WaitForFreeDroneAsync(DestinationZone);
        using var client = await SignedInAsync(userId);
        var price = RoutePlanner.Plan(Destination).Plan!.PriceCents;
        var before = AccountOf(await SnapshotAsync(), userId);

        // s0 je 2 slota kasnije nego obično, pa saga dugo čeka polijetanje.
        var orderId = await StartAsync(userId, Destination, departureDelaySlots: 2);
        await WaitForSagaStateAsync(orderId, SagaState.WaitingTakeoff);

        var key = NewKey();
        Assert.Equal(HttpStatusCode.Accepted, (await CancelAsync(client, orderId, key)).StatusCode);

        var order = await WaitForFinalOrderAsync(userId, orderId);
        Assert.Equal(OrderStatus.Cancelled, order.Status);
        Assert.Equal(StopReason.UserCancelled, order.Reason);
        Assert.Equal(Reasons.Text(StopReason.UserCancelled), order.ReasonText);

        var snapshot = await SnapshotAsync();
        var stored = Assert.Single(snapshot.Orders, o => o.OrderId == orderId);
        Assert.Equal((0L, price, price), (stored.HeldCents, stored.ChargedCents, stored.RefundedCents));
        var refund = Assert.Single(snapshot.Ledger, e => e.OrderId == orderId && e.Type == LedgerType.Refund);
        Assert.Equal(Keys.RefundTxId(orderId), refund.TxId);
        Assert.Equal(price, refund.AmountCents);

        var after = AccountOf(snapshot, userId);
        Assert.Equal((before.BalanceCents, before.HeldCents), (after.BalanceCents, after.HeldCents));

        var droneId = Assert.Single(snapshot.Assignments, a => a.OrderId == orderId).DroneId;
        Assert.Equal(DroneStatus.Free, Assert.Single(snapshot.Drones, d => d.DroneId == droneId).Status);
        Assert.DoesNotContain(snapshot.Slots, cell => cell.OrderId == orderId);

        // Ponovljena potvrda poslije završene sage: isti ishod kao prva, a narudžba i račun ostaju isti.
        await Cluster.WaitUntilAsync(async () => (await SagaAsync(orderId))?.State == SagaState.Done,
            "saga je završena", FinalTimeout);
        Assert.Equal(HttpStatusCode.Accepted, (await CancelAsync(client, orderId, key)).StatusCode);
        var repeated = await SnapshotAsync();
        Assert.Equal(stored, Assert.Single(repeated.Orders, o => o.OrderId == orderId));
        Assert.Equal(after, AccountOf(repeated, userId));
    }

    [Fact]
    public async Task RepeatedCancelIsAcceptedWithoutSecondSignal()
    {
        const string userId = "user5";
        await SeedAsync();
        await WaitForFreeDroneAsync(DestinationZone);
        using var client = await SignedInAsync(userId);

        // Kada je prvi par Reserved, saga čeka ReserveDelayMs prije drugog para. Otkazivanje se primjenjuje
        // tek kada je ishod tog poziva poznat (db.md 7), pa je saga i poslije prve potvrde još u Reserving.
        var orderId = await StartAsync(userId, Destination, reserveDelayMs: ReserveDelayMs);
        await WaitForSagaAsync(orderId, saga => saga is { State: SagaState.Reserving, Pairs: [{ State: PairState.Reserved }, { State: PairState.Pending }, ..] },
            "saga je u Reserving, a prvi par je Reserved");

        var key = NewKey();
        Assert.Equal(HttpStatusCode.Accepted, (await CancelAsync(client, orderId, key)).StatusCode);
        var first = await CancelSignalAsync(orderId);
        Assert.Equal(SignalType.Cancel, first.Type);
        Assert.Equal(key, first.IdempotencyKey);

        // Ponovljena potvrda, i sa istim i sa drugim ključem: 202, a signal ostaje isti.
        Assert.Equal(HttpStatusCode.Accepted, (await CancelAsync(client, orderId, key)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await CancelAsync(client, orderId, NewKey())).StatusCode);
        Assert.Equal(first, await CancelSignalAsync(orderId));
        Assert.True((await SagaAsync(orderId))!.CancelRequested);

        var order = await WaitForFinalOrderAsync(userId, orderId);
        Assert.Equal(OrderStatus.Cancelled, order.Status);
        Assert.Equal(StopReason.UserCancelled, order.Reason);
    }

    [Fact]
    public async Task CancelInFlightIsTooLateThenAlreadyFinishedAndOthersOrderIs404()
    {
        const string userId = "user6";
        await SeedAsync();
        await WaitForFreeDroneAsync(DestinationZone);
        using var client = await SignedInAsync(userId);
        using var other = await SignedInAsync("user7");

        var orderId = await OrderAsync(client, Destination);
        await WaitForSagaStateAsync(orderId, SagaState.InFlight);

        await AssertErrorAsync(HttpStatusCode.Conflict, "too_late", await CancelAsync(client, orderId, NewKey()));
        Assert.False((await SagaAsync(orderId))!.CancelRequested);

        var order = await WaitForFinalOrderAsync(userId, orderId);
        Assert.Equal(OrderStatus.Delivered, order.Status);
        Assert.Null(order.Reason);

        await AssertErrorAsync(HttpStatusCode.Conflict, "already_finished", await CancelAsync(client, orderId, NewKey()));
        await AssertErrorAsync(HttpStatusCode.NotFound, "not_found", await CancelAsync(other, orderId, NewKey()));

        // Dron se vraća do s0 + 2d; test čeka, da ne ometa sljedeći.
        await WaitForDroneFreeAsync(DestinationZone, await DroneOfAsync(DestinationZone, orderId));
    }

    [Fact]
    public async Task CancelWithoutSessionKeyOrOrderIsRejected()
    {
        using var anonymous = NewClient();
        using var client = await SignedInAsync("user7");
        var orderId = Keys.OrderId("user7", NewKey());

        await AssertErrorAsync(HttpStatusCode.Unauthorized, "unauthorized", await CancelAsync(anonymous, orderId, NewKey()));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "invalid_key", await CancelAsync(client, orderId, null));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "invalid_key", await CancelAsync(client, orderId, "a b"));
        await AssertErrorAsync(HttpStatusCode.NotFound, "not_found", await CancelAsync(client, orderId, NewKey()));
        await AssertErrorAsync(HttpStatusCode.NotFound, "not_found", await CancelAsync(client, "not-an-order", NewKey()));
    }

    /// <summary>
    /// Trka otkazivanja i polijetanja (db.md 7): 12 traka, po jedna za svaki dron, sa svojim odredištem na
    /// d = 1 u zoni tog drona, pa se trake ne takmiče ni za dron ni za slot. Svaka traka naručuje tek kada je
    /// dron njene prethodne narudžbe slobodan. s0 je slot kasnije nego obično, pa saga sigurno čeka u
    /// WaitingTakeoff kada se izabere trenutak otkazivanja.
    /// <para>
    /// Oko polovine narudžbi bude isporučeno i naplaćeno, pa bi trka sa user0–user10 poslije nekoliko
    /// pokretanja potrošila njihove račune. Zato svaka traka ima svog <c>test-{guid}</c> korisnika (cjelina 3,
    /// „Kako se provjerava"), a otkazivanje ide direktno na orkestrator, jer Client prima samo user0–user10. Ishodi Accepted
    /// i TooLate su ono što Client vraća kao 202 i 409 <c>too_late</c>; to provjeravaju testovi iznad.
    /// </para>
    /// </summary>
    [Fact]
    public async Task CancelRacingTakeoffHasExactlyOneOutcome()
    {
        await SeedAsync();
        var lanes = RaceLanes();
        Assert.Equal(World.ZoneCount * 3, lanes.Length);
        await WaitForAllDronesFreeAsync();

        var results = (await Task.WhenAll(lanes.Select(lane => Task.Run(() => RunLaneAsync(lane)))))
            .SelectMany(r => r)
            .ToArray();
        Assert.True(results.Length >= MinRaceOrders, $"Trka ima samo {results.Length} narudžbi.");

        var cancelled = results.Where(r => r is { Response: RequestCancelOutcome.Accepted, Status: OrderStatus.Cancelled, Reason: StopReason.UserCancelled }).ToArray();
        var delivered = results.Where(r => r is { Response: RequestCancelOutcome.TooLate, Status: OrderStatus.Delivered, Reason: null }).ToArray();
        var wrong = results.Except(cancelled).Except(delivered).ToArray();
        Assert.True(wrong.Length == 0,
            "Narudžbe sa drugim ishodom:\n" + string.Join("\n", wrong.Select(r => r.ToString())));

        Assert.True(cancelled.Length >= MinEachOutcome, $"Otkazano je samo {cancelled.Length} od {results.Length} narudžbi.");
        Assert.True(delivered.Length >= MinEachOutcome, $"Isporučeno je samo {delivered.Length} od {results.Length} narudžbi.");

        await AssertNoViolationsAsync(results);
    }

    private sealed record RaceLane(int Zone, Sector Destination);

    private sealed record RaceResult(string UserId, string OrderId, int OffsetMs, RequestCancelOutcome Response, OrderStatus Status, StopReason? Reason);

    /// <summary>Po 3 odredišta na d = 1 u svakoj zoni.</summary>
    private static RaceLane[] RaceLanes() =>
        Enumerable.Range(0, World.ZoneCount)
            .SelectMany(zone => World.AllSectors
                .Select(sector => RoutePlanner.Plan(sector).Plan)
                .Where(plan => plan is { Distance: 1 } && plan.Zone == zone)
                .Take(3)
                .Select(plan => new RaceLane(zone, plan!.Destination)))
            .ToArray();

    private async Task<RaceResult[]> RunLaneAsync(RaceLane lane)
    {
        var results = new List<RaceResult>();
        var userId = await SeededTestUserAsync();
        string? droneId = null;

        for (var i = 0; i < RaceOrdersPerDrone; i++)
        {
            if (droneId is not null)
                await WaitForDroneFreeAsync(lane.Zone, droneId);

            var orderId = await StartAsync(userId, lane.Destination, departureDelaySlots: 1);
            var saga = await WaitForSagaStateAsync(orderId, SagaState.WaitingTakeoff);

            var offsetMs = Random.Shared.Next(-RaceWindowMs, RaceWindowMs + 1);
            var at = _clock.SlotStart(saga.DepartureSlot!.Value).AddMilliseconds(offsetMs);
            var wait = at - _clock.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait);

            var key = NewKey();
            var response = await Orchestrator(orderId).RequestCancelAsync(orderId, userId, key, CancellationToken.None);

            var order = await WaitForFinalOrderAsync(userId, orderId);
            results.Add(new RaceResult(userId, orderId, offsetMs, response.Outcome, order.Status, order.Reason));
            droneId = await DroneOfAsync(lane.Zone, orderId);
        }

        await WaitForDroneFreeAsync(lane.Zone, droneId!);
        return results.ToArray();
    }

    /// <summary>
    /// Checker nad podacima trke kada nema aktivnih saga: rezultat je konačan i nema kršenja. Testovi iz
    /// cjeline 3 na istoj instalaciji ostavljaju rezervacije bez sage, pa snimak zadržava samo račune i
    /// dnevnik korisnika trke, redove njenih narudžbi i sve dronove (odluka uz 5.3, 22.12.2026.).
    /// </summary>
    private async Task AssertNoViolationsAsync(RaceResult[] results)
    {
        await Cluster.WaitUntilAsync(async () => (await SnapshotAsync()).ActiveSagaCount == 0, "nema aktivnih saga", FinalTimeout);
        var result = InvariantChecker.Check(RaceSnapshot(await SnapshotAsync(), results));
        Assert.True(result.IsFinal, "Rezultat checker-a nije konačan.");
        Assert.True(result.Violations.Length == 0,
            "Checker je prijavio kršenja:\n" + string.Join("\n", result.Violations.Select(v => $"{v.Rule} {v.Subject}: {v.Details}")));
    }

    /// <summary>
    /// Dio snimka koji pripada trci. Ključ u <c>releases</c> počinje orderId-jem (<c>Keys.ReleaseKey</c>).
    /// Zatvaranja nisu vezana za narudžbu, pa ostaju sva.
    /// </summary>
    private static SystemSnapshot RaceSnapshot(SystemSnapshot snapshot, RaceResult[] results)
    {
        var users = results.Select(r => r.UserId).ToHashSet(StringComparer.Ordinal);
        var orders = results.Select(r => r.OrderId).ToHashSet(StringComparer.Ordinal);

        return snapshot with
        {
            Accounts = snapshot.Accounts.Where(a => users.Contains(a.UserId)).ToArray(),
            Orders = snapshot.Orders.Where(o => users.Contains(o.UserId)).ToArray(),
            Ledger = snapshot.Ledger.Where(e => users.Contains(e.UserId)).ToArray(),
            Assignments = snapshot.Assignments.Where(a => orders.Contains(a.OrderId)).ToArray(),
            Flights = snapshot.Flights.Where(f => orders.Contains(f.OrderId)).ToArray(),
            Slots = snapshot.Slots.Where(c => c.OrderId is { } orderId && orders.Contains(orderId)).ToArray(),
            Releases = snapshot.Releases.Where(r => orders.Contains(r.Key.Split('|')[0])).ToArray(),
            Sagas = snapshot.Sagas.Where(s => orders.Contains(s.OrderId)).ToArray(),
        };
    }

    /// <summary>Pokreće sagu direktno preko orkestratora, sa testnim poljima; vraća orderId.</summary>
    private async Task<string> StartAsync(string userId, Sector destination, int? departureDelaySlots = null, int? reserveDelayMs = null)
    {
        var orderId = Keys.OrderId(userId, NewKey());
        var request = new StartRequest
        {
            OrderId = orderId,
            UserId = userId,
            DestX = destination.X,
            DestY = destination.Y,
            DepartureDelaySlots = departureDelaySlots,
            ReserveDelayMs = reserveDelayMs,
        };
        var result = await Cluster.RetryAsync(() => Orchestrator(orderId).StartAsync(request, CancellationToken.None));
        Assert.Equal(StartOutcome.Created, result.Outcome);
        return orderId;
    }

    /// <summary>
    /// Čita sagu dok ne dođe u traženo stanje i vraća je. Saga koja završi prije toga obara test sa svojim
    /// razlogom, umjesto da test čeka do isteka roka.
    /// </summary>
    private Task<SagaView> WaitForSagaStateAsync(string orderId, SagaState state) =>
        WaitForSagaAsync(orderId, saga => saga.State == state, $"saga je u stanju {state}");

    private async Task<SagaView> WaitForSagaAsync(string orderId, Func<SagaView, bool> condition, string description)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < FinalTimeout)
        {
            var saga = await SagaAsync(orderId);
            if (saga is not null && condition(saga))
                return saga;
            if (saga?.State is SagaState.Done or SagaState.Compensating)
                Assert.Fail($"Saga {orderId} je u {saga.State} sa {saga.StopStatus} i {saga.StopReason}, a čeka se: {description}.");

            await Task.Delay(StatePoll);
        }

        throw new TimeoutException($"Za sagu {orderId} nije ispunjeno: {description}.");
    }

    private Task<SagaView?> SagaAsync(string orderId) =>
        Cluster.RetryAsync(() => Orchestrator(orderId).GetSagaForAdminAsync(orderId, CancellationToken.None));

    /// <summary>Jedini signal otkazivanja sage, iz snimka njene particije.</summary>
    private async Task<Signal> CancelSignalAsync(string orderId)
    {
        var snapshot = await Cluster.RetryAsync(() => Orchestrator(orderId).GetSnapshotAsync(CancellationToken.None));
        var signal = Assert.Single(snapshot.Signals, s => s.Key == Keys.CancelSignalKey(orderId));
        Assert.DoesNotContain(snapshot.Signals, s => Keys.IsSignalKeyOf(s.Key, orderId) && s.Key != Keys.CancelSignalKey(orderId));
        return signal.Signal;
    }

    /// <summary>Čeka da narudžba bude u konačnom stanju i vraća je.</summary>
    private async Task<OrderView> WaitForFinalOrderAsync(string userId, string orderId)
    {
        OrderView? order = null;
        await Cluster.WaitUntilAsync(async () =>
        {
            order = await _proxies.OrderService<IOrderQueries>(PartitionKeyHelper.ForAccount(userId))
                .GetOrderAsync(userId, orderId, CancellationToken.None);
            return order is not null && FinalStatuses.Contains(order.Status);
        }, $"narudžba {orderId} je u konačnom stanju", FinalTimeout);
        return order!;
    }

    private async Task<DroneServiceSnapshot> ZoneSnapshotAsync(int zone) =>
        await Cluster.RetryAsync(() => _proxies.DroneZone<IDroneService>(Keys.ZoneId(zone)).GetSnapshotAsync(CancellationToken.None));

    private async Task<string> DroneOfAsync(int zone, string orderId)
    {
        var assignment = Assert.Single((await ZoneSnapshotAsync(zone)).Assignments, a => a.OrderId == orderId);
        Assert.NotNull(assignment.DroneId);
        return assignment.DroneId!;
    }

    private Task WaitForDroneFreeAsync(int zone, string droneId) =>
        Cluster.WaitUntilAsync(async () =>
                (await ZoneSnapshotAsync(zone)).Drones.Single(d => d.DroneId == droneId).Status == DroneStatus.Free,
            $"dron {droneId} je slobodan", FinalTimeout);

    private Task WaitForFreeDroneAsync(int zone) =>
        Cluster.WaitUntilAsync(async () => (await ZoneSnapshotAsync(zone)).Drones.Any(d => d.Status == DroneStatus.Free),
            $"zona {zone} ima slobodan dron", FinalTimeout);

    private Task WaitForAllDronesFreeAsync() =>
        Cluster.WaitUntilAsync(async () =>
        {
            var zones = await Task.WhenAll(Enumerable.Range(0, World.ZoneCount).Select(ZoneSnapshotAsync));
            return zones.All(z => z.Drones.Length == 3 && z.Drones.All(d => d.Status == DroneStatus.Free));
        }, "svih 12 dronova je slobodno", FinalTimeout);

    private Task<SystemSnapshot> SnapshotAsync() =>
        Cluster.RetryAsync(() => new SnapshotCollector(_proxies, _clock).CollectAsync(CancellationToken.None));

    private static Account AccountOf(SystemSnapshot snapshot, string userId) =>
        Assert.Single(snapshot.Accounts, a => a.UserId == userId);

    private IDeliveryOrchestrator Orchestrator(string orderId) =>
        _proxies.Orchestrator<IDeliveryOrchestrator>(PartitionKeyHelper.ForOrder(orderId));

    /// <summary>Korisnik <c>test-{guid}</c> sa početnim stanjem, koji nijedan drugi test ne koristi.</summary>
    private async Task<string> SeededTestUserAsync()
    {
        var userId = Cluster.NewTestUserId();
        var seed = await Cluster.RetryAsync(() => _proxies.OrderService<IOrderService>(PartitionKeyHelper.ForAccount(userId))
            .SeedAccountAsync(userId, World.InitialBalanceCents, CancellationToken.None));
        Assert.Equal(SeedOutcome.Ok, seed.Outcome);
        return userId;
    }

    /// <summary>Početno stanje; ponovljen seed ništa ne mijenja (db.md 12).</summary>
    private static async Task SeedAsync()
    {
        using var admin = NewClient();
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/admin/seed", null)).StatusCode);
    }

    private static HttpClient NewClient() =>
        new(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = BaseAddress };

    private static async Task<HttpClient> SignedInAsync(string userId)
    {
        var client = NewClient();
        var response = await client.PostAsJsonAsync("/api/session", new { userId });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return client;
    }

    private static string NewKey() => Guid.NewGuid().ToString("N");

    /// <summary>Narudžba kroz Client, kao iz forme (tech.md 3); vraća orderId.</summary>
    private static async Task<string> OrderAsync(HttpClient client, Sector destination)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { x = destination.X, y = destination.Y }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", NewKey());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await JsonOf(response)).GetProperty("orderId").GetString()!;
    }

    private static Task<HttpResponseMessage> CancelAsync(HttpClient client, string orderId, string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/orders/{orderId}/cancel");
        if (key is not null)
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        return client.SendAsync(request);
    }

    private static async Task AssertErrorAsync(HttpStatusCode status, string error, HttpResponseMessage response)
    {
        Assert.Equal(status, response.StatusCode);
        var body = await JsonOf(response);
        Assert.Equal(error, body.GetProperty("error").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("message").GetString()));
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
}
