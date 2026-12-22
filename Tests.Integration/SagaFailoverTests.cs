using System.Fabric;
using System.Fabric.Query;
using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Pad primarne replike tokom sage (zadatak 6.7, tech.md 5.4 i 6.3): DroneService-a tokom leta, i
/// orkestratora, OrderService-a i DroneService-a prije polijetanja. Svaki test koristi svog korisnika i
/// zonu 0. Na početku čeka slobodan dron i da particija ima sve replike, a na kraju da se
/// particija oporavi, pa sljedeći test ne počinje usred failover-a.
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "6.7")]
public sealed class SagaFailoverTests : IAsyncLifetime
{
    private const int Zone = 0;
    private const int TargetReplicaSetSize = 3;

    /// <summary>Iz baze (2, 2) ima d = 4 i rutu 3-2, 4-2, 4-3, 4-4.</summary>
    private static readonly Sector Destination = new(4, 4);

    /// <summary>Pauza prije svakog para osim prvog, pa Reserving traje bar 3 s i pad ga sigurno pogodi.</summary>
    private const int ReserveDelayMs = 1000;

    /// <summary>Pomjeranje polaska, da rezervacija sa pauzama i failover stanu prije s0.</summary>
    private const int DepartureDelaySlots = 3;

    /// <summary>Najmanje čekanje na naplatu koje pokazuje da je Charge zatekao OrderService u failover-u.</summary>
    private static readonly TimeSpan MinChargeWait = TimeSpan.FromMilliseconds(200);

    /// <summary>Koliko prije početka sljedećeg slota pada replika, pa taj slot počinje tokom failover-a.</summary>
    private static readonly TimeSpan CrashLead = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan FinalTimeout = TimeSpan.FromSeconds(120);

    private readonly Proxies _proxies = new(Cluster.CallTimeout, Cluster.Endpoint);
    private readonly ISlotClock _clock = Cluster.SlotClock();
    private readonly FabricClient _fabric = Cluster.Connect();

    /// <summary>Particija koju je test oborio.</summary>
    private Target? _crashed;

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>I kada test padne, sljedeći počinje tek kada je particija ponovo zdrava (cjelina 6, „Kako se provjerava").</summary>
    public async Task DisposeAsync()
    {
        if (_crashed is not null)
            await WaitForStableAsync(_crashed);
        _fabric.Dispose();
    }

    /// <summary>Pada replika dok je dron u k-tom sektoru; za k = 4 nadoknađuje se isporuka.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task FlightContinuesAfterDroneServicePrimaryRestart(int k)
    {
        var partition = await DronePartitionAsync();
        await WaitForStableAsync(partition);

        var (orderId, userId) = await StartAsync();
        await WaitForSagaAsync(orderId, s => s.State == SagaState.InFlight, "InFlight");
        var flying = await SagaAsync(orderId);
        var slot = FlightMath.SectorSlot(flying.DepartureSlot!.Value, k);

        await DelayUntilAsync(_clock.SlotStart(slot + 1) - CrashLead);
        var before = await FlightAsync(orderId);
        Assert.Equal((FlightState.InFlight, k), (before.State, before.Visited.Length));

        var primary = await RestartPrimaryAsync(partition);
        Assert.True(_clock.CurrentSlot == slot, $"Pad nije stigao u slotu {slot}, dok je dron u {k}. sektoru.");

        await WaitForSagaAsync(orderId, s => s.State == SagaState.Done, "Done");
        await AssertPrimaryChangedAsync(partition, primary);

        var snapshot = await OrderSnapshotAsync(orderId, userId);
        var order = Assert.Single(snapshot.Orders);
        Assert.Equal((OrderStatus.Delivered, (StopReason?)null), (order.Status, order.Reason));

        var flight = Assert.Single(snapshot.Flights);
        Assert.Equal((FlightState.Delivered, (string?)null), (flight.State, flight.AbortClosureId));
        AssertVisitedIsRoute(flight, flying.DepartureSlot.Value);
        AssertSingleChargeAndNoViolations(snapshot);
    }

    [Fact]
    public async Task SagaFinishesAfterOrchestratorPrimaryRestartDuringReserving()
    {
        var (orderId, userId) = await PrepareAsync();
        var key = PartitionKeyHelper.ForOrder(orderId);
        var partition = new Target(
            await Cluster.GetPartitionIdAsync(_fabric, Proxies.OrchestratorUri, key),
            PartitionSelector.PartitionKeyOf(Proxies.OrchestratorUri, key));
        await WaitForStableAsync(partition);

        // Prvi par je Reserved, a drugi nije, pa rezervaciji preostaju bar dvije cijele pauze.
        await StartAsync(orderId, userId, ReserveDelayMs, DepartureDelaySlots);
        await WaitForSagaAsync(orderId, s => s.Pairs.Length > 0 && s.Pairs[0].State == PairState.Reserved, "prvi par je Reserved");
        Assert.Equal(PairState.Pending, (await SagaAsync(orderId)).Pairs[1].State);
        var reserving = _clock.UtcNow;
        var primary = await RestartPrimaryAsync(partition);

        // Saga se ovdje ne čita: prvi odgovor nove primarne replike može stići i poslije kraja rezervacije.
        Assert.True(_clock.UtcNow - reserving < TimeSpan.FromMilliseconds(2 * ReserveDelayMs), "Pad nije stigao tokom rezervacije.");

        await AssertFinishedAsync(partition, primary, orderId, userId);
    }

    [Fact]
    public async Task SagaFinishesWhenChargeArrivesDuringOrderServiceFailover()
    {
        var (orderId, userId) = await PrepareAsync();
        var key = PartitionKeyHelper.ForAccount(userId);
        var partition = new Target(
            await Cluster.GetPartitionIdAsync(_fabric, Proxies.OrderServiceUri, key),
            PartitionSelector.PartitionKeyOf(Proxies.OrderServiceUri, key));
        await WaitForStableAsync(partition);

        // Još samo posljednji par, sa pauzom prije njega, pa Charge.
        await StartAsync(orderId, userId, ReserveDelayMs, DepartureDelaySlots);
        await WaitForSagaAsync(orderId, s => s.Pairs.Length > 0 && s.Pairs[^2].State == PairState.Reserved, "pretposljednji par je Reserved");
        await Task.Delay(ReserveDelayMs / 3);
        var primary = await RestartPrimaryAsync(partition);
        Assert.Equal(SagaState.Reserving, (await SagaAsync(orderId)).State);

        await WaitForSagaAsync(orderId, s => s.State != SagaState.Reserving, "Charging");
        var charging = _clock.UtcNow;

        var snapshot = await AssertFinishedAsync(partition, primary, orderId, userId);

        // Bez failover-a naplata je upisana za nekoliko desetina ms od ulaska u Charging.
        var waited = Assert.Single(snapshot.Ledger, e => e.Type == LedgerType.Charge).At - charging;
        Assert.True(waited >= MinChargeWait, $"Charge nije stigao za vrijeme failover-a: upisan je {waited.TotalMilliseconds:0} ms poslije ulaska u Charging.");
    }

    /// <summary>
    /// Pad na početku čekanja, pa se particija oporavi prije s0, i pad neposredno prije s0, pa TakeOff
    /// stiže za vrijeme failover-a.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SagaFinishesAfterDroneServicePrimaryRestartDuringWaitingTakeoff(bool justBeforeDeparture)
    {
        var partition = await DronePartitionAsync();
        await WaitForStableAsync(partition);

        var (orderId, userId) = await PrepareAsync();
        await StartAsync(orderId, userId, reserveDelayMs: null, justBeforeDeparture ? 1 : DepartureDelaySlots);
        await WaitForSagaAsync(orderId, s => s.State == SagaState.WaitingTakeoff, "WaitingTakeoff");
        var departure = _clock.SlotStart((await SagaAsync(orderId)).DepartureSlot!.Value);
        if (justBeforeDeparture)
            await DelayUntilAsync(departure - CrashLead);

        var primary = await RestartPrimaryAsync(partition);
        Assert.True(_clock.UtcNow < departure, "Pad nije stigao prije početka s0.");

        await AssertFinishedAsync(partition, primary, orderId, userId);
    }

    /// <summary>
    /// Isporučena, ili otkazana sa MissedDeparture ako je failover trajao duže od prozora za polijetanje.
    /// </summary>
    private async Task<SystemSnapshot> AssertFinishedAsync(Target partition, long crashedPrimary, string orderId, string userId)
    {
        await WaitForSagaAsync(orderId, s => s.State == SagaState.Done, "Done");
        await AssertPrimaryChangedAsync(partition, crashedPrimary);

        var snapshot = await OrderSnapshotAsync(orderId, userId);
        var order = Assert.Single(snapshot.Orders);
        Assert.True((order.Status, order.Reason) is (OrderStatus.Delivered, null) or (OrderStatus.Cancelled, StopReason.MissedDeparture),
            $"Narudžba {orderId} je {order.Status} sa razlogom {order.Reason}.");
        if (order.Status == OrderStatus.Delivered)
            AssertVisitedIsRoute(Assert.Single(snapshot.Flights), Assert.Single(snapshot.Sagas).DepartureSlot!.Value);
        AssertSingleChargeAndNoViolations(snapshot);
        return snapshot;
    }

    /// <summary>Svaki sektor rute tačno jednom, redom, u slotu s0 + k − 1.</summary>
    private static void AssertVisitedIsRoute(Flight flight, long departureSlot)
    {
        var route = RoutePlanner.Plan(Destination).Plan!.SectorIds();
        Assert.Equal(route.Select((sectorId, i) => (sectorId, departureSlot + i)), flight.Visited.Select(v => (v.SectorId, v.Slot)));
    }

    private static void AssertSingleChargeAndNoViolations(SystemSnapshot snapshot)
    {
        Assert.Single(snapshot.Ledger, e => e.Type == LedgerType.Charge);

        var violations = InvariantChecker.Check(snapshot).Violations;
        Assert.True(violations.Length == 0,
            "Checker je prijavio kršenja:\n" + string.Join("\n", violations.Select(v => $"{v.Rule} {v.Subject}: {v.Details}")));
    }

    /// <summary>Particija koja se obara.</summary>
    private sealed record Target(Guid Id, PartitionSelector Selector);

    private async Task<Target> DronePartitionAsync()
    {
        var zoneId = Keys.ZoneId(Zone);
        var partitions = await _fabric.QueryManager.GetPartitionListAsync(Proxies.DroneServiceUri);
        var id = partitions.Select(p => p.PartitionInformation).OfType<NamedPartitionInformation>().Single(p => p.Name == zoneId).Id;
        return new Target(id, PartitionSelector.PartitionKeyOf(Proxies.DroneServiceUri, zoneId));
    }

    private Task WaitForStableAsync(Target partition) =>
        Cluster.WaitUntilAsync(
            async () => Cluster.IsStable(await Cluster.GetReplicasAsync(_fabric, partition.Id), TargetReplicaSetSize),
            "particija ima spremnu primarnu i dvije sekundarne replike", FinalTimeout);

    /// <summary>Obara primarnu repliku i vraća njen id.</summary>
    private async Task<long> RestartPrimaryAsync(Target partition)
    {
        _crashed = partition;
        var restart = await _fabric.FaultManager.RestartReplicaAsync(
            ReplicaSelector.PrimaryOf(partition.Selector), CompletionMode.DoNotVerify);
        Assert.Equal(partition.Id, restart.SelectedReplica.SelectedPartition.PartitionId);
        return restart.SelectedReplica.ReplicaOrInstanceId;
    }

    /// <summary>Nova primarna je druga replika, pa je pada zaista bilo.</summary>
    private Task AssertPrimaryChangedAsync(Target partition, long crashedPrimary) =>
        Cluster.WaitUntilAsync(async () =>
        {
            var primary = Cluster.ReadyPrimary(await Cluster.GetReplicasAsync(_fabric, partition.Id));
            return primary is not null && primary.Id != crashedPrimary;
        }, $"spremna primarna replika više nije {crashedPrimary}");

    /// <summary>Narudžba polazi u sljedećem slotu, bez pauza u rezervaciji.</summary>
    private async Task<(string OrderId, string UserId)> StartAsync()
    {
        var (orderId, userId) = await PrepareAsync();
        await StartAsync(orderId, userId, reserveDelayMs: null, departureDelaySlots: null);
        return (orderId, userId);
    }

    /// <summary>Novi korisnik sa početnim stanjem, njegov orderId i bar jedan slobodan dron u zoni.</summary>
    private async Task<(string OrderId, string UserId)> PrepareAsync()
    {
        var userId = Cluster.NewTestUserId();
        await Cluster.RetryAsync(() => _proxies.OrderService<IOrderService>(PartitionKeyHelper.ForAccount(userId))
            .SeedAccountAsync(userId, World.InitialBalanceCents, CancellationToken.None));
        await Cluster.RetryAsync(() => Drones().SeedAsync(CancellationToken.None));
        await Cluster.WaitUntilAsync(async () =>
                (await Drones().GetSnapshotAsync(CancellationToken.None)).Drones.Any(d => d.Status == DroneStatus.Free),
            $"zona {Zone} ima slobodan dron", FinalTimeout);
        return (Keys.OrderId(userId, Guid.NewGuid().ToString("N")), userId);
    }

    private async Task StartAsync(string orderId, string userId, int? reserveDelayMs, int? departureDelaySlots)
    {
        var start = await Cluster.RetryAsync(() => Orchestrator(orderId).StartAsync(new StartRequest
        {
            OrderId = orderId,
            UserId = userId,
            DestX = Destination.X,
            DestY = Destination.Y,
            ReserveDelayMs = reserveDelayMs,
            DepartureDelaySlots = departureDelaySlots,
        }, CancellationToken.None));
        Assert.True(start.Outcome is StartOutcome.Created or StartOutcome.Existing, $"Start: {start.Outcome}");
    }

    /// <summary>Čeka uslov nad sagom. Saga koja prije toga završi odmah obara test.</summary>
    private async Task WaitForSagaAsync(string orderId, Func<SagaView, bool> condition, string description)
    {
        var deadline = _clock.UtcNow + FinalTimeout;
        while (true)
        {
            var saga = await SagaAsync(orderId);
            if (condition(saga))
                return;

            Assert.True(saga.State != SagaState.Done, $"Saga {orderId} je Done ({saga.StopStatus}, {saga.StopReason}) prije uslova: {description}.");
            if (_clock.UtcNow >= deadline)
                throw new TimeoutException($"Za {FinalTimeout.TotalSeconds:0} s nije ispunjeno: saga {orderId}, {description} (stanje {saga.State}).");
            await Task.Delay(PollInterval);
        }
    }

    private async Task DelayUntilAsync(DateTime moment)
    {
        var wait = moment - _clock.UtcNow;
        if (wait > TimeSpan.Zero)
            await Task.Delay(wait);
    }

    private async Task<SagaView> SagaAsync(string orderId) =>
        await Cluster.RetryAsync(() => Orchestrator(orderId).GetSagaForAdminAsync(orderId, CancellationToken.None))
        ?? throw new InvalidOperationException($"Saga {orderId} ne postoji.");

    private async Task<Flight> FlightAsync(string orderId) =>
        Assert.Single((await Cluster.RetryAsync(() => Drones().GetSnapshotAsync(CancellationToken.None))).Flights, f => f.OrderId == orderId);

    /// <summary>
    /// Dio snimka koji pripada narudžbi i korisniku testa. Drugi testovi na istoj instalaciji ostavljaju
    /// rezervacije bez sage, pa checker nad cijelim snimkom prijavljuje i njih.
    /// </summary>
    private async Task<SystemSnapshot> OrderSnapshotAsync(string orderId, string userId)
    {
        var snapshot = await Cluster.RetryAsync(() => new SnapshotCollector(_proxies, _clock).CollectAsync(CancellationToken.None));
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

    private IDroneService Drones() => _proxies.DroneZone<IDroneService>(Keys.ZoneId(Zone));

    private IDeliveryOrchestrator Orchestrator(string orderId) =>
        _proxies.Orchestrator<IDeliveryOrchestrator>(PartitionKeyHelper.ForOrder(orderId));
}
