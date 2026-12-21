using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Orkestrator (zadatak 4.3, db.md 7): Start, događaji leta i čitanje sage. Saga se poslije Start-a
/// zaista izvršava. Korisnik bez računa dobija odbijenu narudžbu, pa saga brzo dođe do Done. Za sagu
/// koja ostaje aktivna koristi se korisnik sa računom i <c>FailStep</c> 2: saga ne poziva Assign, pa ne
/// drži dron ni slotove, i čeka u Compensating dok kompenzacija ne bude urađena (cjelina 5).
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "4.3")]
public sealed class OrchestratorTests
{
    private const int ConcurrentStarts = 100;
    private const int FailStepAssign = 2;

    // Odredište iz primjera u db.md 10, drugo odredište iz druge zone i sektor baze.
    private static readonly Sector Destination = new(4, 3);
    private static readonly Sector OtherDestination = new(5, 3);
    private static readonly Sector BaseSector = Zones.BaseOf(0);

    private readonly Proxies _proxies = new(Cluster.CallTimeout, Cluster.Endpoint);

    [Fact]
    public async Task StartWithSameKeyIsExistingAndWithOtherDestinationKeyConflict()
    {
        var userId = Cluster.NewTestUserId();
        var orderId = NewOrderId(userId);

        Assert.Equal(StartOutcome.Created, (await StartAsync(Request(orderId, userId, Destination))).Outcome);
        Assert.Equal(StartOutcome.Existing, (await StartAsync(Request(orderId, userId, Destination))).Outcome);
        Assert.Equal(StartOutcome.KeyConflict, (await StartAsync(Request(orderId, userId, OtherDestination))).Outcome);

        // Saga ostaje sa prvim odredištem.
        var saga = Assert.Single((await SnapshotAsync(orderId)).Sagas, s => s.OrderId == orderId);
        Assert.Equal(userId, saga.UserId);
        Assert.Equal((Destination.X, Destination.Y), (saga.DestX, saga.DestY));
        Assert.Equal(RoutePlanner.Plan(Destination).Plan!.SectorIds(), saga.Route);
    }

    [Fact]
    public async Task StartForBaseSectorIsInvalidDestinationWithoutSaga()
    {
        var userId = Cluster.NewTestUserId();
        var orderId = NewOrderId(userId);

        Assert.Equal(StartOutcome.InvalidDestination, (await StartAsync(Request(orderId, userId, BaseSector))).Outcome);
        Assert.DoesNotContain((await SnapshotAsync(orderId)).Sagas, s => s.OrderId == orderId);
    }

    [Fact]
    public async Task HundredConcurrentStartsGiveOneSagaAndOneActiveSaga()
    {
        var userId = await SeededUserAsync();
        var orderId = NewOrderId(userId);
        var request = Request(orderId, userId, Destination) with { FailStep = FailStepAssign };

        // Svi pozivi kreću odjednom. Start je idempotentan, pa se poziv koji ne uspije zbog isteka
        // zaključavanja smije ponoviti.
        var results = await Task.WhenAll(Enumerable.Range(0, ConcurrentStarts).Select(_ => Task.Run(() => StartAsync(request))));

        Assert.Single(results, r => r.Outcome == StartOutcome.Created);
        Assert.Equal(ConcurrentStarts - 1, results.Count(r => r.Outcome == StartOutcome.Existing));

        var snapshot = await SnapshotAsync(orderId);
        Assert.Single(snapshot.Sagas, s => s.OrderId == orderId);
        Assert.Single(snapshot.ActiveSagaIds, id => id == orderId);
    }

    [Fact]
    public async Task NotifyFlightTwiceGivesOneSignal()
    {
        var userId = await SeededUserAsync();
        var orderId = NewOrderId(userId);
        Assert.Equal(StartOutcome.Created,
            (await StartAsync(Request(orderId, userId, Destination) with { FailStep = FailStepAssign })).Outcome);
        await WaitForStateAsync(orderId, userId, SagaState.Compensating);

        var delivered = new DroneEvent { OrderId = orderId, Type = DroneEventType.Delivered };
        Assert.Equal(NotifyOutcome.Recorded, (await NotifyFlightAsync(delivered)).Outcome);
        Assert.Equal(NotifyOutcome.Recorded, (await NotifyFlightAsync(delivered)).Outcome);

        var signals = (await SnapshotAsync(orderId)).Signals.Where(s => Keys.IsSignalKeyOf(s.Key, orderId)).ToArray();
        var signal = Assert.Single(signals);
        Assert.Equal(Keys.DeliveredSignalKey(orderId), signal.Key);
        Assert.Equal(SignalType.Flight, signal.Signal.Type);
        Assert.Equal(delivered, signal.Signal.Flight);
    }

    [Fact]
    public async Task NotifyFlightForDoneSagaIsIgnored()
    {
        // Bez računa CreateAndHold vraća NoFunds, pa saga odmah prelazi u Done (db.md 4 i 7).
        var userId = Cluster.NewTestUserId();
        var orderId = NewOrderId(userId);
        Assert.Equal(StartOutcome.Created, (await StartAsync(Request(orderId, userId, Destination))).Outcome);
        await WaitForStateAsync(orderId, userId, SagaState.Done);

        var delivered = new DroneEvent { OrderId = orderId, Type = DroneEventType.Delivered };
        Assert.Equal(NotifyOutcome.Ignored, (await NotifyFlightAsync(delivered)).Outcome);
        Assert.DoesNotContain((await SnapshotAsync(orderId)).Signals, s => Keys.IsSignalKeyOf(s.Key, orderId));
    }

    [Fact]
    public async Task GetSagaWithOtherUserIsNull()
    {
        var userId = Cluster.NewTestUserId();
        var otherUserId = Cluster.NewTestUserId();
        var orderId = NewOrderId(userId);
        Assert.Equal(StartOutcome.Created, (await StartAsync(Request(orderId, userId, Destination))).Outcome);

        var own = await Cluster.RetryAsync(() => Queries(orderId).GetSagaAsync(orderId, userId, CancellationToken.None));
        Assert.NotNull(own);
        Assert.Equal(orderId, own.OrderId);

        var other = await Cluster.RetryAsync(() => Queries(orderId).GetSagaAsync(orderId, otherUserId, CancellationToken.None));
        Assert.Null(other);
    }

    private static string NewOrderId(string userId) => Keys.OrderId(userId, Guid.NewGuid().ToString("N"));

    private static StartRequest Request(string orderId, string userId, Sector destination) => new()
    {
        OrderId = orderId,
        UserId = userId,
        DestX = destination.X,
        DestY = destination.Y,
    };

    /// <summary>Testni korisnik sa početnim stanjem, pa CreateAndHold blokira iznos.</summary>
    private async Task<string> SeededUserAsync()
    {
        var userId = Cluster.NewTestUserId();
        var seed = await Cluster.RetryAsync(() => _proxies.OrderService<IOrderService>(PartitionKeyHelper.ForAccount(userId))
            .SeedAccountAsync(userId, World.InitialBalanceCents, CancellationToken.None));
        Assert.Equal(SeedOutcome.Ok, seed.Outcome);
        return userId;
    }

    private Task WaitForStateAsync(string orderId, string userId, SagaState state) =>
        Cluster.WaitUntilAsync(async () =>
                (await Queries(orderId).GetSagaAsync(orderId, userId, CancellationToken.None))?.State == state,
            $"saga {orderId} je u stanju {state}");

    private Task<StartResult> StartAsync(StartRequest request) =>
        Cluster.RetryAsync(() => Orchestrator(request.OrderId).StartAsync(request, CancellationToken.None));

    private Task<NotifyResult> NotifyFlightAsync(DroneEvent droneEvent) =>
        Cluster.RetryAsync(() => Orchestrator(droneEvent.OrderId).NotifyFlightAsync(droneEvent, CancellationToken.None));

    /// <summary>Snimak particije orkestratora kojoj narudžba pripada.</summary>
    private Task<OrchestratorSnapshot> SnapshotAsync(string orderId) =>
        Cluster.RetryAsync(() => Orchestrator(orderId).GetSnapshotAsync(CancellationToken.None));

    private IDeliveryOrchestrator Orchestrator(string orderId) =>
        _proxies.Orchestrator<IDeliveryOrchestrator>(PartitionKeyHelper.ForOrder(orderId));

    private ISagaQueries Queries(string orderId) =>
        _proxies.Orchestrator<ISagaQueries>(PartitionKeyHelper.ForOrder(orderId));
}
