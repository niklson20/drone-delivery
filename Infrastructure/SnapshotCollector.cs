using Contracts;
using Domain;

namespace Infrastructure;

/// <summary>
/// Skuplja snimke svih particija četiri stateful servisa i spaja ih u <see cref="SystemSnapshot"/> (db.md 11).
/// Koriste ga Client i <c>Tests.Integration</c>. Sve particije se pitaju istovremeno, kao fan-out na Vježbi 1;
/// ako jedna ne odgovori, cijeli snimak baca izuzetak, jer checker nad djelimičnim snimkom prijavio bi lažna kršenja.
/// Ne ponavlja pozive (tech.md 4).
/// </summary>
/// <remarks>
/// Redovi iz <c>stormOutbox</c> i <c>signals</c> ne ulaze u snimak (db.md 11).
/// </remarks>
public sealed class SnapshotCollector
{
    private readonly Proxies _proxies;
    private readonly ISlotClock _clock;

    public SnapshotCollector(Proxies proxies, ISlotClock clock)
    {
        _proxies = proxies;
        _clock = clock;
    }

    public async Task<SystemSnapshot> CollectAsync(CancellationToken cancellationToken)
    {
        // Tekući slot se čita prije snimaka particija, pa nijedan red u snimku nije iz kasnijeg slota.
        var currentSlot = _clock.CurrentSlot;

        var orderKeys = await _proxies.Int64PartitionKeysAsync(Proxies.OrderServiceUri);
        var airspaceKeys = await _proxies.Int64PartitionKeysAsync(Proxies.AirspaceServiceUri);
        var orchestratorKeys = await _proxies.Int64PartitionKeysAsync(Proxies.OrchestratorUri);

        var orderCalls = Task.WhenAll(orderKeys.Select(key =>
            _proxies.OrderService<IOrderService>(key).GetSnapshotAsync(cancellationToken)));
        var droneCalls = Task.WhenAll(Enumerable.Range(0, World.ZoneCount).Select(zone =>
            _proxies.DroneZone<IDroneService>(Keys.ZoneId(zone)).GetSnapshotAsync(cancellationToken)));
        var airspaceCalls = Task.WhenAll(airspaceKeys.Select(key =>
            _proxies.Airspace<IAirspaceService>(key).GetSnapshotAsync(cancellationToken)));
        var orchestratorCalls = Task.WhenAll(orchestratorKeys.Select(key =>
            _proxies.Orchestrator<IDeliveryOrchestrator>(key).GetSnapshotAsync(cancellationToken)));

        await Task.WhenAll(orderCalls, droneCalls, airspaceCalls, orchestratorCalls);
        var orders = await orderCalls;
        var drones = await droneCalls;
        var airspace = await airspaceCalls;
        var orchestrator = await orchestratorCalls;

        return new SystemSnapshot
        {
            Accounts = orders.SelectMany(s => s.Accounts).ToArray(),
            Orders = orders.SelectMany(s => s.Orders).ToArray(),
            Ledger = orders.SelectMany(s => s.Ledger).ToArray(),
            Drones = drones.SelectMany(s => s.Drones).ToArray(),
            Assignments = drones.SelectMany(s => s.Assignments).ToArray(),
            Flights = drones.SelectMany(s => s.Flights).ToArray(),
            Slots = airspace.SelectMany(s => s.Slots).ToArray(),
            Releases = airspace.SelectMany(s => s.Releases).ToArray(),
            Closures = airspace.SelectMany(s => s.Closures).ToArray(),
            Sagas = orchestrator.SelectMany(s => s.Sagas).ToArray(),
            ActiveSagaCount = orchestrator.Sum(s => s.ActiveSagaCount),
            CurrentSlot = currentSlot,
        };
    }

    /// <summary>
    /// Broj aktivnih saga na svim particijama orkestratora. Čita se prije i poslije <see cref="CollectAsync"/>,
    /// jer snimak nije atomski (tech.md 10).
    /// </summary>
    public async Task<int> CountActiveSagasAsync(CancellationToken cancellationToken)
    {
        var keys = await _proxies.Int64PartitionKeysAsync(Proxies.OrchestratorUri);
        var snapshots = await Task.WhenAll(keys.Select(key =>
            _proxies.Orchestrator<IDeliveryOrchestrator>(key).GetSnapshotAsync(cancellationToken)));
        return snapshots.Sum(s => s.ActiveSagaCount);
    }

    /// <summary>Sage sa svih particija orkestratora, za metrike (tech.md 10).</summary>
    public async Task<Saga[]> CollectSagasAsync(CancellationToken cancellationToken)
    {
        var keys = await _proxies.Int64PartitionKeysAsync(Proxies.OrchestratorUri);
        var snapshots = await Task.WhenAll(keys.Select(key =>
            _proxies.Orchestrator<IDeliveryOrchestrator>(key).GetSnapshotAsync(cancellationToken)));
        return snapshots.SelectMany(s => s.Sagas).ToArray();
    }
}
