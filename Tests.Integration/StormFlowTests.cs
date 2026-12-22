using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Oluja kroz cijelu sagu (zadatak 6.3, prd.md 6, tech.md 7): prije polijetanja, u letu i pomjeren polazak,
/// i prekid leta bez obavještenja, dok je slanje iz <c>stormOutbox</c> pauzirano (zadatak 6.4).
/// Svaki test koristi svog korisnika i zonu 0, na početku čeka da sva 3 drona budu slobodna, a na kraju istek
/// svog zatvaranja, jer iste sektore koriste i drugi testovi.
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "6.3")]
public sealed class StormFlowTests
{
    private const int Zone = 0;

    // Iz baze (2, 2): (4, 4) ima d = 4 i rutu 3-2, 4-2, 4-3, 4-4, a (4, 3) d = 3.
    private static readonly Sector FarDestination = new(4, 4);
    private static readonly Sector NearDestination = new(4, 3);

    /// <summary>Prvi sektor obje rute.</summary>
    private static readonly Sector FirstSector = new(3, 2);

    /// <summary>Pomjeranje polaska, da saga sigurno čeka u WaitingTakeoff dok se sektor zatvara.</summary>
    private const int DepartureDelaySlots = 4;

    /// <summary>Koliko tekućeg slota mora preostati da zatvaranje i njegova obrada stanu u njega.</summary>
    private static readonly TimeSpan MinimumSlotRemainder = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan FinalTimeout = TimeSpan.FromSeconds(90);

    private static readonly Uri ClientAddress = new("http://localhost:8080");

    private readonly Proxies _proxies = new(Cluster.CallTimeout, Cluster.Endpoint);
    private readonly ISlotClock _clock = Cluster.SlotClock();

    [Fact]
    public async Task ClosingBeforeTakeoffCancelsRefundsAndReleasesEverything()
    {
        var (orderId, userId) = await StartAsync(FarDestination, DepartureDelaySlots);
        await WaitForStateAsync(orderId, SagaState.WaitingTakeoff);
        var waiting = await SagaAsync(orderId);
        Assert.All(waiting.Pairs, pair => Assert.Equal(PairState.Reserved, pair.State));
        var droneId = await DroneOfAsync(orderId);

        // Interval obuhvata slot u kojem saga drži (4, 4).
        var slots = (int)(waiting.Pairs[^1].Slot - _clock.CurrentSlot);
        var (closureId, closure) = await CloseAsync(FarDestination, slots);
        try
        {
            Assert.Equal(1, closure.AffectedOrders);
            await WaitForStateAsync(orderId, SagaState.Done);

            var snapshot = await OrderSnapshotAsync(orderId, userId);
            AssertOrder(snapshot, OrderStatus.Cancelled, StopReason.Storm);
            var saga = Assert.Single(snapshot.Sagas);
            Assert.Equal((OrderStatus.Cancelled, StopReason.Storm, closureId), (saga.StopStatus, saga.StopReason, saga.StormClosureId));

            AssertLedger(snapshot, Keys.RefundTxId(orderId), LedgerType.Refund);

            Assert.Empty(snapshot.Flights);
            Assert.Equal(AssignmentState.Released, Assert.Single(snapshot.Assignments).State);
            Assert.Equal(DroneStatus.Free, (await DroneAsync(droneId)).Status);

            Assert.Empty(snapshot.Slots);
            Assert.All(saga.Pairs, pair => Assert.Equal(PairState.Released, pair.State));
            AssertNoViolations(snapshot);
        }
        finally
        {
            await WaitForSlotAsync(closure.ToSlot + 1);
        }
    }

    /// <summary>Sektor (4, 4) se zatvara dok je dron u k-tom sektoru rute; za k = 4 dron je već u njemu.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ClosingAheadOfFlyingDroneReturnsItAndRefunds(int k)
    {
        var (orderId, userId) = await StartAsync(FarDestination);
        await WaitForStateAsync(orderId, SagaState.InFlight);
        var flying = await SagaAsync(orderId);
        var departureSlot = flying.DepartureSlot!.Value;
        var droneId = await DroneOfAsync(orderId);

        // Prvo se čeka upisan ulazak u k-ti sektor, pa zatvaranje i prekid stanu u isti slot.
        var slot = FlightMath.SectorSlot(departureSlot, k);
        await WaitForSlotAsync(slot);
        await PollAsync(async () => (await FlightAsync(orderId)).Visited.Length == k, $"let {orderId} je u {k}. sektoru");
        Assert.True(Remainder() >= MinimumSlotRemainder && _clock.CurrentSlot == slot, "Test je propustio početak slota.");

        var (closureId, closure) = await CloseAsync(FarDestination, slots: FarRouteLength - k);
        try
        {
            Assert.Equal(1, closure.AffectedOrders);

            // Dron je Returning do početka slota s0 + 2k, a slobodan od tog slota.
            var freeAtSlot = departureSlot + 2 * k;
            await PollAsync(async () => (await FlightAsync(orderId)).State == FlightState.Aborted, $"let {orderId} je prekinut");
            var returning = await DroneAsync(droneId);
            Assert.Equal((DroneStatus.Returning, (string?)null, (long?)freeAtSlot), (returning.Status, returning.OrderId, returning.FreeAtSlot));
            await PollAsync(async () => (await DroneAsync(droneId)).Status == DroneStatus.Free, $"dron {droneId} je slobodan");
            Assert.Equal(freeAtSlot, _clock.CurrentSlot);

            await WaitForStateAsync(orderId, SagaState.Done);
            var snapshot = await OrderSnapshotAsync(orderId, userId);
            AssertOrder(snapshot, OrderStatus.Refunded, StopReason.Storm);
            var saga = Assert.Single(snapshot.Sagas);
            Assert.Equal((OrderStatus.Refunded, StopReason.Storm, closureId, (int?)k),
                (saga.StopStatus, saga.StopReason, saga.StormClosureId, saga.AbortK));

            AssertLedger(snapshot, Keys.StormRefundTxId(orderId), LedgerType.StormRefund);

            // Visited su tačno prvih k parova, bez ponavljanja.
            var pairs = flying.Pairs.Select(p => (p.SectorId, p.Slot)).ToArray();
            var flight = Assert.Single(snapshot.Flights);
            Assert.Equal(closureId, flight.AbortClosureId);
            Assert.Equal(pairs.Take(k), flight.Visited.Select(v => (v.SectorId, v.Slot)));
            Assert.Equal(AssignmentState.Flown, Assert.Single(snapshot.Assignments).State);

            // Parovi do k ostaju rezervisani kao istorija, a parovi iza k su oslobođeni.
            Assert.Equal(pairs.Take(k), snapshot.Slots.OrderBy(c => c.Slot).Select(c => (c.SectorId, c.Slot)));
            Assert.Equal(
                Enumerable.Range(1, pairs.Length).Select(i => i <= k ? PairState.Reserved : PairState.Released),
                saga.Pairs.Select(p => p.State));

            AssertNoViolations(snapshot);

            // Ponovljen Abort, i sa drugim zatvaranjem, vraća isti ishod i ne mijenja let (db.md 5).
            var repeated = await AbortAsync(orderId, NewClosureId());
            Assert.Equal((AbortOutcome.Aborted, (int?)k, (long?)freeAtSlot), (repeated.Outcome, repeated.K, repeated.FreeAtSlot));
            Assert.Equal(closureId, (await FlightAsync(orderId)).AbortClosureId);
        }
        finally
        {
            await WaitForSlotAsync(closure.ToSlot + 1);
        }
    }

    [Fact]
    public async Task ClosingFirstSectorForOneSlotDelaysDepartureByOneSlot()
    {
        // Račun, dronovi i prvi pozivi su spremni prije zatvaranja, pa Start stiže u istom slotu.
        var userId = await PrepareAsync();
        while (Remainder() < MinimumSlotRemainder)
            await WaitForSlotAsync(_clock.CurrentSlot + 1);

        var (closureId, closure) = await CloseAsync(FirstSector, slots: 1);
        Assert.Equal(closure.FromSlot, closure.ToSlot);
        var orderId = await StartAsync(userId, NearDestination, departureDelaySlots: null);
        await WaitForStateAsync(orderId, SagaState.Done);

        var snapshot = await OrderSnapshotAsync(orderId, userId);
        AssertOrder(snapshot, OrderStatus.Delivered, null);
        var saga = Assert.Single(snapshot.Sagas);
        Assert.Equal(
            new FailedAttempt
            {
                Attempt = 1,
                SectorId = Keys.SectorId(FirstSector),
                Slot = closure.FromSlot,
                Cause = ReserveOutcome.Closed,
                ClosureId = closureId,
            },
            Assert.Single(saga.FailedAttempts));

        // Prvi pokušaj je imao s0 = zatvoren slot, a drugi polazi slot kasnije.
        Assert.Equal((2, (long?)closure.FromSlot + 1), (saga.Attempt, saga.DepartureSlot));
        Assert.Equal(saga.Pairs.Select(p => (p.SectorId, p.Slot)),
            Assert.Single(snapshot.Flights).Visited.Select(v => (v.SectorId, v.Slot)));
        AssertNoViolations(snapshot);

        // Isporučen let se više ne prekida, a narudžba koja nije letjela nema let (tech.md 4).
        Assert.Equal(AbortOutcome.AlreadyDelivered, (await AbortAsync(orderId, NewClosureId())).Outcome);
        Assert.Equal(FlightState.Delivered, (await FlightAsync(orderId)).State);
        var unknown = Keys.OrderId(userId, Guid.NewGuid().ToString("N"));
        Assert.Equal(AbortOutcome.NotFound, (await AbortAsync(unknown, NewClosureId())).Outcome);
    }

    /// <summary>
    /// Slanje iz <c>stormOutbox</c> je pauzirano, pa saga ne zna za oluju: let prekida ConfirmEntry na ulasku u
    /// zatvoren sektor, a saga to saznaje samo iz događaja Aborted (tech.md 7). Obavještenje koje stigne poslije
    /// kraja sage se zanemaruje.
    /// </summary>
    [Fact]
    [Trait("Zadatak", "6.4")]
    public async Task ClosedEntryAbortsFlightWithoutNoticeAndLateNoticeIsIgnored()
    {
        // Sektor (4, 4) se zatvara dok je dron u prvom sektoru, a prekid je tek na ulasku u njega.
        const int closedAtK = 1;
        var visitedLength = FarRouteLength - 1;

        var (orderId, userId) = await StartAsync(FarDestination);
        await WaitForStateAsync(orderId, SagaState.InFlight);
        var flying = await SagaAsync(orderId);
        var departureSlot = flying.DepartureSlot!.Value;
        var droneId = await DroneOfAsync(orderId);
        var pairs = flying.Pairs.Select(p => (p.SectorId, p.Slot)).ToArray();

        await SetStormOutboxPausedThroughClientAsync(paused: true);
        try
        {
            Assert.Equal(FlightMath.SectorSlot(departureSlot, closedAtK), _clock.CurrentSlot);
            var (closureId, closure) = await CloseAsync(FarDestination, slots: FarRouteLength - closedAtK);
            Assert.Equal(1, closure.AffectedOrders);
            Assert.InRange(pairs[^1].Slot, closure.FromSlot, closure.ToSlot);
            var notice = new StormNotice
            {
                ClosureId = closureId,
                OrderId = orderId,
                Attempt = flying.Attempt,
                SectorId = pairs[^1].SectorId,
                Slot = pairs[^1].Slot,
            };

            // Bez obavještenja dron leti dalje, do posljednjeg otvorenog sektora.
            await PollAsync(async () => (await FlightAsync(orderId)).Visited.Length == visitedLength,
                $"let {orderId} je u {visitedLength}. sektoru");
            Assert.Equal(FlightState.InFlight, (await FlightAsync(orderId)).State);
            Assert.Equal(SagaState.InFlight, (await SagaAsync(orderId)).State);

            await WaitForStateAsync(orderId, SagaState.Done);

            // Obavještenje još nije poslato, pa je saga za prekid mogla saznati samo iz događaja Aborted.
            Assert.Equal(notice, Assert.Single(await NoticesAsync(closureId)));

            var freeAtSlot = departureSlot + 2 * visitedLength;
            await PollAsync(async () => (await DroneAsync(droneId)).Status == DroneStatus.Free, $"dron {droneId} je slobodan");
            Assert.Equal(freeAtSlot, _clock.CurrentSlot);

            var before = await OrderSnapshotAsync(orderId, userId);
            AssertOrder(before, OrderStatus.Refunded, StopReason.Storm);
            AssertLedger(before, Keys.StormRefundTxId(orderId), LedgerType.StormRefund);
            var saga = Assert.Single(before.Sagas);
            Assert.Equal((OrderStatus.Refunded, StopReason.Storm, closureId, (int?)visitedLength),
                (saga.StopStatus, saga.StopReason, saga.StormClosureId, saga.AbortK));

            var flight = Assert.Single(before.Flights);
            Assert.Equal((FlightState.Aborted, closureId), (flight.State, flight.AbortClosureId));
            Assert.Equal(pairs.Take(visitedLength), flight.Visited.Select(v => (v.SectorId, v.Slot)));

            // Invarijanta 4: nijedan prođen par nije zatvoren, a par na čijem je ulasku let prekinut jeste.
            var cells = (await SnapshotAsync()).Slots.ToDictionary(c => (c.SectorId, c.Slot));
            Assert.All(flight.Visited, v => Assert.Null(cells[(v.SectorId, v.Slot)].ClosureId));
            var closedCell = cells[pairs[^1]];
            Assert.Equal((closureId, (string?)null), (closedCell.ClosureId, closedCell.OrderId));
            AssertNoViolations(before);

            // Poruka se briše tek poslije odgovora orkestratora; bez signala taj odgovor je bio Ignored.
            await SetStormOutboxPausedThroughClientAsync(paused: false);
            await PollAsync(async () => (await NoticesAsync(closureId)).Length == 0,
                $"obavještenje {closureId} je obrisano iz stormOutbox");
            var orchestrator = await Cluster.RetryAsync(() => Orchestrator(orderId).GetSnapshotAsync(CancellationToken.None));
            Assert.DoesNotContain(orchestrator.Signals, s => Keys.IsSignalKeyOf(s.Key, orderId));

            Assert.Equal(StateOf(before), StateOf(await OrderSnapshotAsync(orderId, userId)));
        }
        finally
        {
            await Cluster.SetStormOutboxPausedAsync(_proxies, paused: false);
        }
    }

    /// <summary>Stanje narudžbe kao tekst, za poređenje dva snimka; nizovi u zapisima se inače porede po referenci.</summary>
    private static string StateOf(SystemSnapshot snapshot) => JsonSerializer.Serialize(new
    {
        snapshot.Accounts,
        snapshot.Orders,
        Ledger = snapshot.Ledger.OrderBy(e => e.TxId, StringComparer.Ordinal),
        Drones = snapshot.Drones.OrderBy(d => d.DroneId, StringComparer.Ordinal),
        snapshot.Assignments,
        snapshot.Flights,
        Slots = snapshot.Slots.OrderBy(c => c.Slot),
        Releases = snapshot.Releases.OrderBy(r => r.Key, StringComparer.Ordinal),
        snapshot.Sagas,
    });

    /// <summary>Pauza kroz rutu POST <c>/api/admin/storm-outbox</c> (tech.md 9).</summary>
    private static async Task SetStormOutboxPausedThroughClientAsync(bool paused)
    {
        using var client = new HttpClient { BaseAddress = ClientAddress };
        var response = await client.PostAsJsonAsync("/api/admin/storm-outbox", new { paused });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<StormNotice[]> NoticesAsync(string closureId) =>
        (await Cluster.RetryAsync(() => _proxies.Airspace<IAirspaceService>(PartitionKeyHelper.ForSector(Keys.SectorId(FarDestination)))
            .GetSnapshotAsync(CancellationToken.None)))
        .StormOutbox.Where(n => n.ClosureId == closureId).ToArray();

    private static int FarRouteLength => RoutePlanner.Plan(FarDestination).Plan!.SectorIds().Length;

    private static void AssertOrder(SystemSnapshot snapshot, OrderStatus status, StopReason? reason)
    {
        var order = Assert.Single(snapshot.Orders);
        Assert.Equal((status, reason), (order.Status, order.Reason));
    }

    /// <summary>Cijeli iznos je vraćen, jednom stavkom sa sopstvenim txId.</summary>
    private static void AssertLedger(SystemSnapshot snapshot, string refundTxId, LedgerType refundType)
    {
        var order = Assert.Single(snapshot.Orders);
        Assert.Equal((0L, order.PriceCents, order.PriceCents), (order.HeldCents, order.ChargedCents, order.RefundedCents));

        var refund = Assert.Single(snapshot.Ledger, e => e.Type is LedgerType.Refund or LedgerType.StormRefund);
        Assert.Equal((refundTxId, refundType, order.PriceCents), (refund.TxId, refund.Type, refund.AmountCents));

        var account = Assert.Single(snapshot.Accounts);
        Assert.Equal((World.InitialBalanceCents, 0L), (account.BalanceCents, account.HeldCents));
    }

    private static void AssertNoViolations(SystemSnapshot snapshot)
    {
        var violations = InvariantChecker.Check(snapshot).Violations;
        Assert.True(violations.Length == 0,
            "Checker je prijavio kršenja:\n" + string.Join("\n", violations.Select(v => $"{v.Rule} {v.Subject}: {v.Details}")));
    }

    /// <summary>
    /// Dio snimka koji pripada narudžbi i korisniku testa. Drugi testovi na istoj instalaciji ostavljaju
    /// rezervacije bez sage, pa checker nad cijelim snimkom prijavljuje i njih.
    /// </summary>
    private async Task<SystemSnapshot> OrderSnapshotAsync(string orderId, string userId)
    {
        var snapshot = await SnapshotAsync();
        return snapshot with
        {
            Accounts = snapshot.Accounts.Where(a => a.UserId == userId).ToArray(),
            Orders = snapshot.Orders.Where(o => o.UserId == userId).ToArray(),
            Ledger = snapshot.Ledger.Where(e => e.UserId == userId).ToArray(),
            Assignments = snapshot.Assignments.Where(a => a.OrderId == orderId).ToArray(),
            Flights = snapshot.Flights.Where(f => f.OrderId == orderId).ToArray(),
            Slots = snapshot.Slots.Where(c => c.OrderId == orderId).ToArray(),
            Releases = snapshot.Releases.Where(r => r.Key.StartsWith(orderId + "|", StringComparison.Ordinal)).ToArray(),
            Sagas = snapshot.Sagas.Where(s => s.OrderId == orderId).ToArray(),
        };
    }

    private Task<SystemSnapshot> SnapshotAsync() =>
        Cluster.RetryAsync(() => new SnapshotCollector(_proxies, _clock).CollectAsync(CancellationToken.None));

    private async Task<(string OrderId, string UserId)> StartAsync(Sector destination, int? departureDelaySlots = null)
    {
        var userId = await PrepareAsync();
        return (await StartAsync(userId, destination, departureDelaySlots), userId);
    }

    private async Task<string> StartAsync(string userId, Sector destination, int? departureDelaySlots)
    {
        var orderId = Keys.OrderId(userId, Guid.NewGuid().ToString("N"));
        var start = await Cluster.RetryAsync(() => Orchestrator(orderId).StartAsync(new StartRequest
        {
            OrderId = orderId,
            UserId = userId,
            DestX = destination.X,
            DestY = destination.Y,
            DepartureDelaySlots = departureDelaySlots,
        }, CancellationToken.None));
        Assert.True(start.Outcome is StartOutcome.Created or StartOutcome.Existing, $"Start: {start.Outcome}");
        return orderId;
    }

    /// <summary>Novi korisnik sa početnim stanjem i sva 3 drona zone slobodna.</summary>
    private async Task<string> PrepareAsync()
    {
        var userId = Cluster.NewTestUserId();
        await Cluster.RetryAsync(() => _proxies.OrderService<IOrderService>(PartitionKeyHelper.ForAccount(userId))
            .SeedAccountAsync(userId, World.InitialBalanceCents, CancellationToken.None));
        await Cluster.RetryAsync(() => Drones().SeedAsync(CancellationToken.None));
        await Cluster.WaitUntilAsync(async () =>
                (await Drones().GetSnapshotAsync(CancellationToken.None)).Drones.All(d => d.Status == DroneStatus.Free),
            $"sva 3 drona zone {Zone} su slobodna", FinalTimeout);
        return userId;
    }

    private async Task<(string ClosureId, CloseSectorResult Result)> CloseAsync(Sector sector, int slots)
    {
        var sectorId = Keys.SectorId(sector);
        var request = new CloseSectorRequest { ClosureId = NewClosureId(), SectorId = sectorId, Slots = slots };
        var result = await Cluster.RetryAsync(() => _proxies.Airspace<IAirspaceService>(PartitionKeyHelper.ForSector(sectorId))
            .CloseSectorAsync(request, CancellationToken.None));
        return (request.ClosureId, result);
    }

    private Task<AbortResult> AbortAsync(string orderId, string closureId) =>
        Cluster.RetryAsync(() => Drones().AbortAsync(orderId, closureId, CancellationToken.None));

    private async Task<SagaView> SagaAsync(string orderId) =>
        await Cluster.RetryAsync(() => Orchestrator(orderId).GetSagaForAdminAsync(orderId, CancellationToken.None))
        ?? throw new InvalidOperationException($"Saga {orderId} ne postoji.");

    /// <summary>
    /// Čeka stanje sage. Saga koja je završila umjesto da dođe u traženo stanje odmah obara test.
    /// </summary>
    private Task WaitForStateAsync(string orderId, SagaState state) =>
        PollAsync(async () =>
        {
            var saga = await SagaAsync(orderId);
            Assert.True(saga.State == state || saga.State != SagaState.Done,
                $"Saga {orderId} je Done ({saga.StopStatus}, {saga.StopReason}) umjesto {state}.");
            return saga.State == state;
        }, $"saga {orderId} je u stanju {state}");

    /// <summary>Kao <see cref="Cluster.WaitUntilAsync"/>, ali sa kraćim razmakom i bez skrivanja grešaka.</summary>
    private async Task PollAsync(Func<Task<bool>> condition, string description)
    {
        var deadline = _clock.UtcNow + FinalTimeout;
        while (!await condition())
        {
            if (_clock.UtcNow >= deadline)
                throw new TimeoutException($"Za {FinalTimeout.TotalSeconds:0} s nije ispunjeno: {description}.");
            await Task.Delay(PollInterval);
        }
    }

    private async Task WaitForSlotAsync(long slot)
    {
        while (_clock.CurrentSlot < slot)
        {
            var wait = _clock.SlotStart(slot) - _clock.UtcNow;
            await Task.Delay(wait > TimeSpan.FromMilliseconds(1) ? wait : TimeSpan.FromMilliseconds(1));
        }
    }

    /// <summary>Koliko je ostalo do kraja tekućeg slota.</summary>
    private TimeSpan Remainder() => _clock.SlotStart(_clock.CurrentSlot + 1) - _clock.UtcNow;

    private async Task<string> DroneOfAsync(string orderId) =>
        Assert.Single((await DroneSnapshotAsync()).Assignments, a => a.OrderId == orderId).DroneId!;

    private async Task<Drone> DroneAsync(string droneId) =>
        Assert.Single((await DroneSnapshotAsync()).Drones, d => d.DroneId == droneId);

    private async Task<Flight> FlightAsync(string orderId) =>
        Assert.Single((await DroneSnapshotAsync()).Flights, f => f.OrderId == orderId);

    private Task<DroneServiceSnapshot> DroneSnapshotAsync() =>
        Cluster.RetryAsync(() => Drones().GetSnapshotAsync(CancellationToken.None));

    private static string NewClosureId() => Keys.ClosureId(Guid.NewGuid());

    private IDroneService Drones() => _proxies.DroneZone<IDroneService>(Keys.ZoneId(Zone));

    private IDeliveryOrchestrator Orchestrator(string orderId) =>
        _proxies.Orchestrator<IDeliveryOrchestrator>(PartitionKeyHelper.ForOrder(orderId));
}
