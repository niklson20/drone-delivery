using System.Fabric;
using Contracts;
using Domain;
using Microsoft.Extensions.Logging;
using Microsoft.ServiceFabric.Data;
using Microsoft.ServiceFabric.Data.Collections;
using Microsoft.ServiceFabric.Services.Communication.Runtime;
using Microsoft.ServiceFabric.Services.Remoting.V2.FabricTransport.Runtime;
using Microsoft.ServiceFabric.Services.Runtime;

namespace DroneService;

/// <summary>
/// Dronovi, dodjele i letovi jedne zone (db.md 5). Particija je imenovana, <c>zone-{n}</c>, i iz
/// njenog imena se čita zona. Za sada Seed i GetSnapshot (zadatak 3.5); Assign i Release dolaze
/// u 3.6, TakeOff i let u 4.4, a Abort u 6.3.
/// </summary>
internal sealed class DroneService : StatefulService, IDroneService
{
    private const string DronesDictionary = "drones";
    private const string AssignmentsDictionary = "assignments";
    private const string FlightsDictionary = "flights";

    // Čekanje na zaključan red traje najviše 2 s (tech.md 4).
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    private readonly ILogger _logger;

    public DroneService(StatefulServiceContext context, ILogger logger)
        : base(context)
    {
        _logger = logger;
    }

    /// <summary>Zona ove particije, iz imena <c>zone-{n}</c> (db.md 2).</summary>
    private int Zone => Zones.OfPartitionName(((NamedPartitionInformation)Partition.PartitionInfo).Name);

    // Bez listenOnSecondary: čita se samo sa primarne replike (tech.md 4, db.md 1).
    protected override IEnumerable<ServiceReplicaListener> CreateServiceReplicaListeners() => new[]
    {
        new ServiceReplicaListener(ctx => new FabricTransportServiceRemotingListener(ctx, this))
    };

    public async Task<SeedResult> SeedAsync(CancellationToken cancellationToken)
    {
        var zone = Zone;
        var drones = await StateManager.GetOrAddAsync<IReliableDictionary<string, Drone>>(DronesDictionary);

        using var tx = StateManager.CreateTransaction();

        // Dronovi se zaključavaju rastućim redom droneId (db.md 5), pa dva istovremena seed-a čekaju
        // jedan drugog, a drugi nalazi dronove koje je upisao prvi.
        var added = 0;
        foreach (var droneId in Zones.DroneIdsOf(zone).Order(StringComparer.Ordinal))
        {
            var existing = await drones.TryGetValueAsync(tx, droneId, LockMode.Update, LockTimeout, cancellationToken);

            // Ponovljen seed ne mijenja postojeće dronove, ni kada nisu slobodni (db.md 12).
            if (existing.HasValue)
                continue;

            var drone = new Drone { DroneId = droneId, Status = DroneStatus.Free, OrderId = null, FreeAtSlot = null };
            await drones.AddAsync(tx, droneId, drone, LockTimeout, cancellationToken);
            added++;
        }

        if (added > 0)
            await tx.CommitAsync();

        var result = new SeedResult { Outcome = SeedOutcome.Ok };
        _logger.LogInformation("Seed zone {ZoneId}: upisano {Added} novih dronova, {Outcome}",
            Keys.ZoneId(zone), added, result.Outcome);
        return result;
    }

    public Task<AssignResult> AssignAsync(string orderId, CancellationToken cancellationToken) =>
        throw new NotImplementedException("Assign dolazi u zadatku 3.6.");

    public Task<DroneReleaseResult> ReleaseAsync(string orderId, CancellationToken cancellationToken) =>
        throw new NotImplementedException("Release dolazi u zadatku 3.6.");

    public Task<TakeOffResult> TakeOffAsync(TakeOffRequest request, CancellationToken cancellationToken) =>
        throw new NotImplementedException("TakeOff dolazi u zadatku 4.4.");

    public Task<AbortResult> AbortAsync(string orderId, string closureId, CancellationToken cancellationToken) =>
        throw new NotImplementedException("Abort dolazi u zadatku 6.3.");

    public async Task<DroneServiceSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var drones = await StateManager.GetOrAddAsync<IReliableDictionary<string, Drone>>(DronesDictionary);
        var assignments = await StateManager.GetOrAddAsync<IReliableDictionary<string, Assignment>>(AssignmentsDictionary);
        var flights = await StateManager.GetOrAddAsync<IReliableDictionary<string, Flight>>(FlightsDictionary);

        using var tx = StateManager.CreateTransaction();
        return new DroneServiceSnapshot
        {
            Drones = await ReadAllAsync(drones, tx, cancellationToken),
            Assignments = await ReadAllAsync(assignments, tx, cancellationToken),
            Flights = await ReadAllAsync(flights, tx, cancellationToken),
        };
    }

    /// <summary>Sve vrijednosti kolekcije, bez izmjene (tech.md 4, Snimci).</summary>
    private static async Task<TValue[]> ReadAllAsync<TValue>(IReliableDictionary<string, TValue> dictionary,
        ITransaction tx, CancellationToken cancellationToken)
    {
        var rows = new List<TValue>();
        var enumerable = await dictionary.CreateEnumerableAsync(tx);
        using var enumerator = enumerable.GetAsyncEnumerator();
        while (await enumerator.MoveNextAsync(cancellationToken))
            rows.Add(enumerator.Current.Value);

        return rows.ToArray();
    }
}
