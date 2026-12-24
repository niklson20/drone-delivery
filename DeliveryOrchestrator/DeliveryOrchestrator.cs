using System.Fabric;
using Contracts;
using Domain;
using Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.ServiceFabric.Services.Communication.Runtime;
using Microsoft.ServiceFabric.Services.Remoting.V2.FabricTransport.Runtime;
using Microsoft.ServiceFabric.Services.Runtime;

namespace DeliveryOrchestrator;

/// <summary>
/// Saga narudžbe (db.md 7, tech.md 5): Start, čitanje sage, događaji leta i snimak (zadatak 4.3),
/// otkazivanje (5.3) i obavještenja o oluji (6.1). <c>RunAsync</c> na primarnoj replici pokreće
/// <see cref="SagaRunner"/>, koji jedini mijenja red u <c>sagas</c> poslije kreiranja.
/// </summary>
internal sealed class DeliveryOrchestrator : StatefulService, IDeliveryOrchestrator, ISagaQueries
{
    private readonly AppSettings _settings;
    private readonly ISlotClock _clock;
    private readonly Proxies _proxies;
    private readonly ILogger _logger;
    private readonly SagaStore _store;

    // Petlja postoji samo dok radi RunAsync, na primarnoj replici.
    private volatile SagaRunner? _runner;

    public DeliveryOrchestrator(StatefulServiceContext context, AppSettings settings, ISlotClock clock,
        Proxies proxies, ILogger logger)
        : base(context)
    {
        _settings = settings;
        _clock = clock;
        _proxies = proxies;
        _logger = logger;
        _store = new SagaStore(StateManager);
    }

    // Jedan listener za IDeliveryOrchestrator i ISagaQueries (tech.md 4).
    // Bez listenOnSecondary: čita se samo sa primarne replike (tech.md 4, db.md 1).
    protected override IEnumerable<ServiceReplicaListener> CreateServiceReplicaListeners() => new[]
    {
        new ServiceReplicaListener(ctx => new FabricTransportServiceRemotingListener(ctx, this))
    };

    protected override async Task RunAsync(CancellationToken cancellationToken)
    {
        // Nova primarna replika čita activeSagas i nastavlja svaku sagu od upisanog stanja (tech.md 5.4).
        var runner = new SagaRunner(_store, new SagaParticipants(_proxies), _clock, new SagaLog(_logger),
            TimeSpan.FromMilliseconds(_settings.SagaTickMs));
        _runner = runner;
        try
        {
            await runner.RunAsync(cancellationToken);
        }
        finally
        {
            _runner = null;
        }
    }

    public async Task<StartResult> StartAsync(StartRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Keys.IsValidOrderId(request.OrderId))
            throw new ArgumentException("Neispravan orderId.", nameof(request));
        ArgumentException.ThrowIfNullOrEmpty(request.UserId);

        // Client provjerava odredište prije poziva (tech.md 3), a ovo je druga provjera: saga se ne pravi.
        var route = RoutePlanner.Plan(new Sector(request.DestX, request.DestY));
        if (!route.IsOk)
            return Log(request, StartOutcome.InvalidDestination);

        var test = TestFieldsOf(request);
        var sagas = await _store.SagasAsync();

        using var tx = _store.CreateTransaction();

        // Red sage je zaključan, pa od istovremenih Start iste narudžbe samo prvi upisuje sagu (db.md 7).
        var existing = await SagaStore.LockSagaAsync(sagas, tx, request.OrderId, cancellationToken);
        if (existing is not null)
        {
            // Isti ključ sa drugim odredištem je KeyConflict; postojeća saga se ne mijenja (tech.md 3).
            var same = existing.UserId == request.UserId
                       && existing.DestX == request.DestX
                       && existing.DestY == request.DestY;
            return Log(request, same ? StartOutcome.Existing : StartOutcome.KeyConflict);
        }

        var plan = route.Plan!;
        var now = _clock.UtcNow;
        var saga = new Saga
        {
            OrderId = request.OrderId,
            UserId = request.UserId,
            DestX = request.DestX,
            DestY = request.DestY,
            Route = plan.SectorIds(),
            PriceCents = plan.PriceCents,
            State = SagaState.Creating,
            Pairs = [],
            FailedAttempts = [],
            FailStep = test.FailStep,
            ReserveDelayMs = test.ReserveDelayMs,
            DepartureDelaySlots = test.DepartureDelaySlots,
            CreatedAt = now,
            UpdatedAt = now,
        };

        // Red u sagas i activeSagas u istoj transakciji (db.md 7): poslije Commit-a saga je trajno zapisana.
        await _store.AddAsync(tx, saga, cancellationToken);
        await tx.CommitAsync();

        _runner?.Wake();
        return Log(request, StartOutcome.Created);
    }

    public async Task<RequestCancelResult> RequestCancelAsync(string orderId, string userId, string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (!Keys.IsValidOrderId(orderId))
            throw new ArgumentException("Neispravan orderId.", nameof(orderId));
        ArgumentException.ThrowIfNullOrEmpty(userId);
        if (!Keys.IsValidIdempotencyKey(idempotencyKey))
            throw new ArgumentException("Neispravan Idempotency-Key.", nameof(idempotencyKey));

        var sagas = await _store.SagasAsync();

        using var tx = _store.CreateTransaction();

        // Red sage je zaključan dok se provjerava stanje i upisuje signal. Petlja zaključava isti red dok
        // provjerava signale i upisuje TakingOff, pa uspijeva samo ono što dođe prvo (db.md 7, tech.md 6.2).
        var saga = await SagaStore.LockSagaAsync(sagas, tx, orderId, cancellationToken);

        // Ishodi redom provjere iz db.md 7.
        RequestCancelOutcome outcome;
        var added = false;
        if (saga is null || saga.UserId != userId)
        {
            outcome = RequestCancelOutcome.NotFound;
        }
        else if (saga is { State: SagaState.Done or SagaState.Compensating, StopReason: StopReason.UserCancelled })
        {
            // Otkazivanje je već uspjelo, pa ponovljena potvrda vraća isti ishod kao prva, bez novog signala.
            // Ključ se ne poredi, jer se signal koji ga čuva briše kada saga završi (db.md 7).
            outcome = RequestCancelOutcome.Accepted;
        }
        else if (saga.State is SagaState.Done or SagaState.Compensating)
        {
            outcome = RequestCancelOutcome.AlreadyFinished;
        }
        else if (saga.State is SagaState.TakingOff or SagaState.InFlight or SagaState.StormReturning)
        {
            outcome = RequestCancelOutcome.TooLate;
        }
        else
        {
            // Ključ signala je isti pri svakom ponavljanju, pa ponovljena potvrda nema dodatni efekat.
            added = await _store.TryAddSignalAsync(tx, Keys.CancelSignalKey(orderId), new Signal
            {
                Type = SignalType.Cancel,
                At = _clock.UtcNow,
                IdempotencyKey = idempotencyKey,
            }, cancellationToken);
            if (added)
                await tx.CommitAsync();

            outcome = RequestCancelOutcome.Accepted;
        }

        if (added)
            _runner?.Wake();

        _logger.LogInformation("RequestCancel {OrderId}, stanje {State}: {Outcome}, novi signal: {Added}",
            orderId, saga?.State, outcome, added);
        return new RequestCancelResult { Outcome = outcome };
    }

    public async Task<NotifyResult> NotifyStormAsync(StormNotice notice, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notice);
        if (!Keys.IsValidOrderId(notice.OrderId))
            throw new ArgumentException("Neispravan orderId.", nameof(notice));
        ArgumentException.ThrowIfNullOrEmpty(notice.ClosureId);

        // Da li saga drži navedeni par odlučuje SagaDecider, a ne ovaj poziv (tech.md 7).
        var (outcome, added) = await RecordSignalAsync(notice.OrderId, Keys.StormSignalKey(notice.OrderId, notice.ClosureId),
            new Signal { Type = SignalType.Storm, At = _clock.UtcNow, Storm = notice }, cancellationToken);

        _logger.LogInformation(
            "NotifyStorm {OrderId}, zatvaranje {ClosureId}, pokušaj {Attempt}, sektor {SectorId}, slot {Slot}: {Outcome}, novi signal: {Added}",
            notice.OrderId, notice.ClosureId, notice.Attempt, notice.SectorId, notice.Slot, outcome, added);
        return new NotifyResult { Outcome = outcome };
    }

    public async Task<NotifyResult> NotifyFlightAsync(DroneEvent droneEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(droneEvent);
        if (!Keys.IsValidOrderId(droneEvent.OrderId))
            throw new ArgumentException("Neispravan orderId.", nameof(droneEvent));

        var key = droneEvent.Type switch
        {
            DroneEventType.Delivered => Keys.DeliveredSignalKey(droneEvent.OrderId),
            DroneEventType.Aborted => Keys.AbortedSignalKey(droneEvent.OrderId),
            _ => throw new ArgumentOutOfRangeException(nameof(droneEvent), droneEvent.Type, "Nepoznat događaj leta."),
        };

        var (outcome, added) = await RecordSignalAsync(droneEvent.OrderId, key,
            new Signal { Type = SignalType.Flight, At = _clock.UtcNow, Flight = droneEvent }, cancellationToken);

        _logger.LogInformation("NotifyFlight {OrderId}, događaj {Event}: {Outcome}, novi signal: {Added}",
            droneEvent.OrderId, droneEvent.Type, outcome, added);
        return new NotifyResult { Outcome = outcome };
    }

    /// <summary>
    /// Upisuje signal iz outbox-a za sagu koja nije Done i budi petlju. Vraća ishod i da li je signal nov.
    /// </summary>
    private async Task<(NotifyOutcome Outcome, bool Added)> RecordSignalAsync(string orderId, string key, Signal signal,
        CancellationToken cancellationToken)
    {
        var sagas = await _store.SagasAsync();

        using var tx = _store.CreateTransaction();

        // Red sage je zaključan, pa signal ne može biti upisan poslije transakcije koja upisuje Done
        // i briše signale (db.md 7).
        var saga = await SagaStore.LockSagaAsync(sagas, tx, orderId, cancellationToken);

        NotifyOutcome outcome;
        var added = false;
        if (saga is null or { State: SagaState.Done })
        {
            // Signal za završenu sagu se potvrđuje, ali ne upisuje; outbox ga zatim briše (db.md 7 i 9).
            outcome = NotifyOutcome.Ignored;
        }
        else
        {
            added = await _store.TryAddSignalAsync(tx, key, signal, cancellationToken);
            if (added)
                await tx.CommitAsync();

            // Ponovljena poruka nalazi isti ključ: Recorded, bez novog upisa.
            outcome = NotifyOutcome.Recorded;
        }

        if (added)
            _runner?.Wake();

        return (outcome, added);
    }

    public async Task<SagaView?> GetSagaAsync(string orderId, string userId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(orderId);
        ArgumentException.ThrowIfNullOrEmpty(userId);

        // Tuđa saga se ne razlikuje od nepostojeće (tech.md 4).
        return await ReadViewAsync(orderId, saga => saga.UserId == userId, cancellationToken);
    }

    public async Task<SagaView?> GetSagaForAdminAsync(string orderId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(orderId);

        // Bez provjere vlasnika; samo za admin rute (tech.md 4).
        return await ReadViewAsync(orderId, _ => true, cancellationToken);
    }

    public Task<OrchestratorSnapshot> GetSnapshotAsync(CancellationToken cancellationToken) =>
        _store.SnapshotAsync(cancellationToken);

    /// <summary>Saga kao <see cref="SagaView"/>, ili null ako je nema ili je <paramref name="visible"/> odbije.</summary>
    private async Task<SagaView?> ReadViewAsync(string orderId, Func<Saga, bool> visible, CancellationToken cancellationToken)
    {
        var sagas = await _store.SagasAsync();

        using var tx = _store.CreateTransaction();
        var saga = await sagas.TryGetValueAsync(tx, orderId, SagaStore.LockTimeout, cancellationToken);
        if (!saga.HasValue || !visible(saga.Value))
            return null;

        var cancelRequested = await _store.HasSignalAsync(tx, Keys.CancelSignalKey(orderId), cancellationToken);
        return ToView(saga.Value, cancelRequested);
    }

    private static SagaView ToView(Saga saga, bool cancelRequested) => new()
    {
        OrderId = saga.OrderId,
        DestX = saga.DestX,
        DestY = saga.DestY,
        State = saga.State,
        Attempt = saga.Attempt,
        DepartureSlot = saga.DepartureSlot,
        Pairs = saga.Pairs,
        FailedAttempts = saga.FailedAttempts,
        StopStatus = saga.StopStatus,
        StopReason = saga.StopReason,
        StormClosureId = saga.StormClosureId,
        CancelRequested = cancelRequested,
        CreatedAt = saga.CreatedAt,
    };

    /// <summary>
    /// Testna polja zahtjeva. Kada TestMode nije uključen, zanemaruju se (tech.md 9, db.md 7); Client
    /// ih tada ni ne šalje. Vrijednost van opsega iz tech.md 9 je greška u pozivu, jer je Client odbija sa 400.
    /// </summary>
    private (int? FailStep, int? ReserveDelayMs, int? DepartureDelaySlots) TestFieldsOf(StartRequest request)
    {
        if (!_settings.TestMode)
            return (null, null, null);

        if (request.FailStep is < Reasons.MinFailStep or > Reasons.MaxFailStep)
            throw new ArgumentOutOfRangeException(nameof(request), request.FailStep, "FailStep mora biti od 1 do 4.");
        if (request.ReserveDelayMs is < 0 or > StartRequest.MaxReserveDelayMs)
            throw new ArgumentOutOfRangeException(nameof(request), request.ReserveDelayMs, "ReserveDelayMs mora biti od 0 do 10000.");
        if (request.DepartureDelaySlots is < 0 or > StartRequest.MaxDepartureDelaySlots)
            throw new ArgumentOutOfRangeException(nameof(request), request.DepartureDelaySlots, "DepartureDelaySlots mora biti od 0 do 10.");

        return (request.FailStep, request.ReserveDelayMs, request.DepartureDelaySlots);
    }

    private StartResult Log(StartRequest request, StartOutcome outcome)
    {
        _logger.LogInformation("Start {OrderId}, odredište ({DestX}, {DestY}): {Outcome}",
            request.OrderId, request.DestX, request.DestY, outcome);
        return new StartResult { Outcome = outcome };
    }
}
