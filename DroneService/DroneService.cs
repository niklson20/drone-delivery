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
/// njenog imena se čita zona. Seed i GetSnapshot (zadatak 3.5) i Assign i Release (3.6); TakeOff
/// i let dolaze u 4.4, a Abort u 6.3.
/// </summary>
internal sealed class DroneService : StatefulService, IDroneService
{
    private const string DronesDictionary = "drones";
    private const string AssignmentsDictionary = "assignments";
    private const string FlightsDictionary = "flights";

    // Čekanje na zaključan red traje najviše 2 s (tech.md 4).
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    private readonly ISlotClock _clock;
    private readonly ILogger _logger;

    public DroneService(StatefulServiceContext context, ISlotClock clock, ILogger logger)
        : base(context)
    {
        _clock = clock;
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

    public async Task<AssignResult> AssignAsync(string orderId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(orderId);

        var drones = await StateManager.GetOrAddAsync<IReliableDictionary<string, Drone>>(DronesDictionary);
        var assignments = await StateManager.GetOrAddAsync<IReliableDictionary<string, Assignment>>(AssignmentsDictionary);

        using var tx = StateManager.CreateTransaction();

        // Redoslijed zaključavanja: red u assignments, pa dronovi rastućim redom droneId (db.md 5).
        var assignment = await assignments.TryGetValueAsync(tx, orderId, LockMode.Update, LockTimeout, cancellationToken);

        AssignResult result;
        var repeated = assignment.HasValue;
        if (assignment.HasValue)
        {
            // Ponovljen Assign vraća isti dron; zakašnjeli Assign poslije oslobađanja se odbija,
            // pa dron ne ostaje trajno dodijeljen (db.md 5).
            result = assignment.Value.State == AssignmentState.Active
                ? new AssignResult { Outcome = AssignOutcome.Assigned, DroneId = assignment.Value.DroneId }
                : new AssignResult { Outcome = AssignOutcome.AlreadyReleased, DroneId = null };
        }
        else
        {
            result = new AssignResult { Outcome = AssignOutcome.NoDrone, DroneId = null };
            var currentSlot = _clock.CurrentSlot;

            // Dronovi se čitaju uvijek istim redom i sa LockMode.Update, pa dvije istovremene dodjele
            // ne uzimaju isti dron i ne blokiraju jedna drugu (db.md 5).
            foreach (var droneId in Zones.DroneIdsOf(Zone).Order(StringComparer.Ordinal))
            {
                var drone = await drones.TryGetValueAsync(tx, droneId, LockMode.Update, LockTimeout, cancellationToken);
                if (!drone.HasValue || !IsAvailable(drone.Value, currentSlot))
                    continue;

                await drones.SetAsync(tx, droneId,
                    drone.Value with { Status = DroneStatus.Assigned, OrderId = orderId, FreeAtSlot = null },
                    LockTimeout, cancellationToken);

                // AddAsync, a ne SetAsync: ako bi dodjela ipak već postojala, transakcija pada kao
                // tehnička greška umjesto da se dodjela pregazi, a ponovljen poziv nalazi postojeću.
                var active = new Assignment { OrderId = orderId, DroneId = droneId, State = AssignmentState.Active };
                await assignments.AddAsync(tx, orderId, active, LockTimeout, cancellationToken);
                await tx.CommitAsync();

                result = new AssignResult { Outcome = AssignOutcome.Assigned, DroneId = droneId };
                break;
            }

            // NoDrone: bez upisa (db.md 5).
        }

        _logger.LogInformation("Assign {OrderId} u zoni {ZoneId}: {Outcome}, dron {DroneId}, ponovljen: {Repeated}",
            orderId, Keys.ZoneId(Zone), result.Outcome, result.DroneId, repeated);
        return result;
    }

    public async Task<DroneReleaseResult> ReleaseAsync(string orderId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(orderId);

        var drones = await StateManager.GetOrAddAsync<IReliableDictionary<string, Drone>>(DronesDictionary);
        var assignments = await StateManager.GetOrAddAsync<IReliableDictionary<string, Assignment>>(AssignmentsDictionary);

        using var tx = StateManager.CreateTransaction();

        // Redoslijed zaključavanja: red u assignments, pa dron (db.md 5).
        var assignment = await assignments.TryGetValueAsync(tx, orderId, LockMode.Update, LockTimeout, cancellationToken);

        DroneReleaseOutcome outcome;
        string? droneId = null;
        if (!assignment.HasValue)
        {
            // Trag bez drona: zakašnjeli Assign ga nalazi i vraća AlreadyReleased (db.md 5).
            var trace = new Assignment { OrderId = orderId, DroneId = null, State = AssignmentState.Released };
            await assignments.AddAsync(tx, orderId, trace, LockTimeout, cancellationToken);
            await tx.CommitAsync();
            outcome = DroneReleaseOutcome.Ok;
        }
        else if (assignment.Value.State == AssignmentState.Released)
        {
            // Ponovljen poziv ništa ne mijenja.
            outcome = DroneReleaseOutcome.Ok;
            droneId = assignment.Value.DroneId;
        }
        else if (assignment.Value.State == AssignmentState.Flown)
        {
            // Dron je poletio i let je završen: pivot je pređen, kao i za dron InFlight (db.md 5, tech.md 6.2).
            outcome = DroneReleaseOutcome.NotAllowed;
            droneId = assignment.Value.DroneId;
        }
        else
        {
            droneId = assignment.Value.DroneId
                ?? throw new InvalidOperationException($"Aktivna dodjela {orderId} nema dron.");
            var drone = await drones.TryGetValueAsync(tx, droneId, LockMode.Update, LockTimeout, cancellationToken);

            if (drone.HasValue && drone.Value.Status == DroneStatus.InFlight && drone.Value.OrderId == orderId)
            {
                // Pivot je pređen: dron je poletio, pa se dodjela više ne oslobađa (db.md 5).
                outcome = DroneReleaseOutcome.NotAllowed;
            }
            else if (drone.HasValue && drone.Value.Status == DroneStatus.Assigned && drone.Value.OrderId == orderId)
            {
                await drones.SetAsync(tx, droneId,
                    drone.Value with { Status = DroneStatus.Free, OrderId = null, FreeAtSlot = null },
                    LockTimeout, cancellationToken);
                await assignments.SetAsync(tx, orderId, assignment.Value with { State = AssignmentState.Released },
                    LockTimeout, cancellationToken);
                await tx.CommitAsync();
                outcome = DroneReleaseOutcome.Ok;
            }
            else
            {
                // Aktivna dodjela uvijek ima svoj dron u stanju Assigned ili InFlight (invarijanta 2).
                throw new InvalidOperationException(
                    $"Aktivna dodjela {orderId} ima dron {droneId} u stanju {(drone.HasValue ? drone.Value.Status.ToString() : "nepostojeći")}.");
            }
        }

        _logger.LogInformation("Release {OrderId} u zoni {ZoneId}: {Outcome}, dron {DroneId}, bila dodjela: {Existed}",
            orderId, Keys.ZoneId(Zone), outcome, droneId, assignment.HasValue);
        return new DroneReleaseResult { Outcome = outcome };
    }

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

    /// <summary>
    /// Dron se smije dodijeliti: Free, ili Returning čiji je povratak završen (FreeAtSlot ≤ tekući
    /// slot), a FinishReturn ga još nije oslobodio (db.md 5).
    /// </summary>
    private static bool IsAvailable(Drone drone, long currentSlot) =>
        drone.Status == DroneStatus.Free
        || (drone.Status == DroneStatus.Returning && drone.FreeAtSlot <= currentSlot);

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
