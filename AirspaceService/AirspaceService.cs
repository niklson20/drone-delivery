using System.Fabric;
using Contracts;
using Domain;
using Microsoft.Extensions.Logging;
using Microsoft.ServiceFabric.Data;
using Microsoft.ServiceFabric.Data.Collections;
using Microsoft.ServiceFabric.Services.Communication.Runtime;
using Microsoft.ServiceFabric.Services.Remoting.V2.FabricTransport.Runtime;
using Microsoft.ServiceFabric.Services.Runtime;

namespace AirspaceService;

/// <summary>
/// Rezervacije parova (sektor, slot), tragovi oslobađanja i zatvaranja (db.md 6).
/// Reserve i GetSnapshot (zadatak 3.1) i Release (3.7); ConfirmEntry, CloseSector i GetClosures
/// dolaze u 3.8, a pauza <c>stormOutbox</c>-a u 6.4.
/// </summary>
internal sealed class AirspaceService : StatefulService, IAirspaceService
{
    private const string SlotsDictionary = "slots";
    private const string ReleasesDictionary = "releases";
    private const string ClosuresDictionary = "closures";

    // Čekanje na zaključan red traje najviše 2 s (tech.md 4).
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    private readonly ISlotClock _clock;
    private readonly ILogger _logger;

    public AirspaceService(StatefulServiceContext context, ISlotClock clock, ILogger logger)
        : base(context)
    {
        _clock = clock;
        _logger = logger;
    }

    // Bez listenOnSecondary: čita se samo sa primarne replike (tech.md 4, db.md 1).
    protected override IEnumerable<ServiceReplicaListener> CreateServiceReplicaListeners() => new[]
    {
        new ServiceReplicaListener(ctx => new FabricTransportServiceRemotingListener(ctx, this))
    };

    public async Task<ReserveResult> ReserveAsync(ReserveRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.OrderId);
        ArgumentException.ThrowIfNullOrEmpty(request.DroneId);
        ArgumentException.ThrowIfNullOrEmpty(request.SectorId);

        // Redovi za prošle i tekući slot se ne mijenjaju rezervacijom (db.md 6, T3).
        if (request.Slot <= _clock.CurrentSlot)
            return Log(request, new ReserveResult { Outcome = ReserveOutcome.SlotStarted });

        var slotKey = Keys.SlotKey(request.SectorId, request.Slot);
        var releaseKey = Keys.ReleaseKey(request.OrderId, request.Attempt, request.SectorId);

        var slots = await StateManager.GetOrAddAsync<IReliableDictionary<string, SlotCell>>(SlotsDictionary);
        var releases = await StateManager.GetOrAddAsync<IReliableDictionary<string, ReleaseMark>>(ReleasesDictionary);

        using var tx = StateManager.CreateTransaction();

        // Prvo red u slots, pa tek onda releases (redoslijed zaključavanja iz db.md 6).
        var cell = await slots.TryGetValueAsync(tx, slotKey, LockMode.Update, LockTimeout, cancellationToken);
        var release = await releases.TryGetValueAsync(tx, releaseKey, LockTimeout, cancellationToken);

        ReserveResult result;
        if (release.HasValue)
        {
            result = new ReserveResult { Outcome = ReserveOutcome.AlreadyReleased };
        }
        else if (!cell.HasValue)
        {
            var reserved = new SlotCell
            {
                SectorId = request.SectorId,
                Slot = request.Slot,
                OrderId = request.OrderId,
                DroneId = request.DroneId,
                Attempt = request.Attempt,
            };
            await slots.SetAsync(tx, slotKey, reserved, LockTimeout, cancellationToken);
            await tx.CommitAsync();
            result = new ReserveResult { Outcome = ReserveOutcome.Reserved };
        }
        else if (cell.Value.ClosureId is { } closureId)
        {
            result = new ReserveResult { Outcome = ReserveOutcome.Closed, ClosureId = closureId };
        }
        else if (cell.Value.OrderId == request.OrderId && cell.Value.Attempt == request.Attempt)
        {
            result = new ReserveResult { Outcome = ReserveOutcome.Reserved };
        }
        else
        {
            // Red drži druga narudžba, ili ista narudžba iz drugog pokušaja.
            result = new ReserveResult { Outcome = ReserveOutcome.Taken };
        }

        return Log(request, result);
    }

    public async Task<SlotReleaseResult> ReleaseAsync(string orderId, int attempt, string sectorId, long slot,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(orderId);
        ArgumentException.ThrowIfNullOrEmpty(sectorId);

        // Sat se ne provjerava: kompenzacija oslobađa i tekući i prošli slot (db.md 6).
        var slotKey = Keys.SlotKey(sectorId, slot);
        var releaseKey = Keys.ReleaseKey(orderId, attempt, sectorId);

        var slots = await StateManager.GetOrAddAsync<IReliableDictionary<string, SlotCell>>(SlotsDictionary);
        var releases = await StateManager.GetOrAddAsync<IReliableDictionary<string, ReleaseMark>>(ReleasesDictionary);

        using var tx = StateManager.CreateTransaction();

        // Isti redoslijed kao u Reserve: red u slots, pa releases (db.md 6).
        var cell = await slots.TryGetValueAsync(tx, slotKey, LockMode.Update, LockTimeout, cancellationToken);
        var release = await releases.TryGetValueAsync(tx, releaseKey, LockMode.Update, LockTimeout, cancellationToken);

        // Trag ostaje i kada rezervacija ne postoji, da zakašnjeli Reserve ne zauzme par (db.md 6).
        if (!release.HasValue)
        {
            var mark = new ReleaseMark { Slot = slot, ReleasedAt = _clock.UtcNow };
            await releases.AddAsync(tx, releaseKey, mark, LockTimeout, cancellationToken);
        }

        var held = cell.HasValue && cell.Value.OrderId == orderId && cell.Value.Attempt == attempt;
        if (held && cell.Value.ClosureId is not null)
        {
            // Zatvaranje ostaje, briše se samo rezervacija.
            await slots.SetAsync(tx, slotKey, cell.Value with { OrderId = null, DroneId = null, Attempt = null },
                LockTimeout, cancellationToken);
        }
        else if (held)
        {
            // Slobodan i otvoren par nema red (db.md 6).
            await slots.TryRemoveAsync(tx, slotKey, LockTimeout, cancellationToken);
        }

        if (!release.HasValue || held)
            await tx.CommitAsync();

        _logger.LogInformation(
            "Release {OrderId}, pokušaj {Attempt}, sektor {SectorId}, slot {Slot}: {Outcome}, bila rezervacija: {Held}, ponovljen: {Repeated}",
            orderId, attempt, sectorId, slot, SlotReleaseOutcome.Ok, held, release.HasValue);
        return new SlotReleaseResult { Outcome = SlotReleaseOutcome.Ok };
    }

    public Task<ConfirmEntryResult> ConfirmEntryAsync(string orderId, string sectorId, long slot,
        CancellationToken cancellationToken) =>
        throw new NotImplementedException("ConfirmEntry dolazi u zadatku 3.8.");

    public Task<CloseSectorResult> CloseSectorAsync(CloseSectorRequest request, CancellationToken cancellationToken) =>
        throw new NotImplementedException("CloseSector dolazi u zadatku 3.8.");

    public Task<SetStormOutboxPausedResult> SetStormOutboxPausedAsync(bool paused, CancellationToken cancellationToken) =>
        throw new NotImplementedException("Pauza slanja iz stormOutbox dolazi u zadatku 6.4.");

    public async Task<AirspaceServiceSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var slots = await StateManager.GetOrAddAsync<IReliableDictionary<string, SlotCell>>(SlotsDictionary);
        var releases = await StateManager.GetOrAddAsync<IReliableDictionary<string, ReleaseMark>>(ReleasesDictionary);
        var closures = await StateManager.GetOrAddAsync<IReliableDictionary<string, Closure>>(ClosuresDictionary);

        using var tx = StateManager.CreateTransaction();
        return new AirspaceServiceSnapshot
        {
            Slots = await ReadAllAsync(slots, tx, (_, cell) => cell, cancellationToken),
            Releases = await ReadAllAsync(releases, tx, (key, mark) => new ReleaseEntry { Key = key, Mark = mark },
                cancellationToken),
            Closures = await ReadAllAsync(closures, tx, (_, closure) => closure, cancellationToken),
        };
    }

    /// <summary>Svi redovi kolekcije, pretvoreni u zapise snimka.</summary>
    private static async Task<T[]> ReadAllAsync<TValue, T>(IReliableDictionary<string, TValue> dictionary,
        ITransaction tx, Func<string, TValue, T> select, CancellationToken cancellationToken)
    {
        var rows = new List<T>();
        var enumerable = await dictionary.CreateEnumerableAsync(tx);
        using var enumerator = enumerable.GetAsyncEnumerator();
        while (await enumerator.MoveNextAsync(cancellationToken))
            rows.Add(select(enumerator.Current.Key, enumerator.Current.Value));

        return rows.ToArray();
    }

    private ReserveResult Log(ReserveRequest request, ReserveResult result)
    {
        _logger.LogInformation(
            "Reserve {OrderId}, pokušaj {Attempt}, sektor {SectorId}, slot {Slot}: {Outcome}",
            request.OrderId, request.Attempt, request.SectorId, request.Slot, result.Outcome);
        return result;
    }
}
