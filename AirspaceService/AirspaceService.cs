using System.Fabric;
using Contracts;
using Domain;
using Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.ServiceFabric.Data;
using Microsoft.ServiceFabric.Data.Collections;
using Microsoft.ServiceFabric.Services.Communication.Runtime;
using Microsoft.ServiceFabric.Services.Remoting.V2.FabricTransport.Runtime;
using Microsoft.ServiceFabric.Services.Runtime;

namespace AirspaceService;

/// <summary>
/// Rezervacije parova (sektor, slot), tragovi oslobađanja, zatvaranja i obavještenja o oluji (db.md 6).
/// <c>RunAsync</c> na primarnoj replici šalje obavještenja iz <c>stormOutbox</c> orkestratoru (tech.md 7).
/// </summary>
internal sealed class AirspaceService : StatefulService, IAirspaceService, IAirspaceQueries
{
    private const string SlotsDictionary = "slots";
    private const string ReleasesDictionary = "releases";
    private const string ClosuresDictionary = "closures";
    private const string StormOutboxDictionary = "stormOutbox";

    // Broj pokušaja zatvaranja na granici slota (db.md 6).
    private const int MaxCloseAttempts = 3;

    // Čekanje na zaključan red traje najviše 2 s (tech.md 4).
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    private readonly AppSettings _settings;
    private readonly ISlotClock _clock;
    private readonly Proxies _proxies;
    private readonly ILogger _logger;

    // Pauza slanja iz stormOutbox, samo u testnom režimu; nije trajna (db.md 6).
    private volatile bool _stormOutboxPaused;

    public AirspaceService(StatefulServiceContext context, AppSettings settings, ISlotClock clock, Proxies proxies,
        ILogger logger)
        : base(context)
    {
        _settings = settings;
        _clock = clock;
        _proxies = proxies;
        _logger = logger;
    }

    // Bez listenOnSecondary: čita se samo sa primarne replike (tech.md 4, db.md 1).
    protected override IEnumerable<ServiceReplicaListener> CreateServiceReplicaListeners() => new[]
    {
        new ServiceReplicaListener(ctx => new FabricTransportServiceRemotingListener(ctx, this))
    };

    /// <summary>
    /// Petlja primarne replike: svakih <c>OutboxTickMs</c> šalje sve iz <c>stormOutbox</c> (tech.md 7).
    /// Poruka koja nije poslata ponavlja se u sljedećem otkucaju (T6).
    /// </summary>
    protected override async Task RunAsync(CancellationToken cancellationToken)
    {
        var tick = TimeSpan.FromMilliseconds(_settings.OutboxTickMs);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await SendStormOutboxAsync(cancellationToken);
                await Task.Delay(tick, cancellationToken);
            }
        }
        finally
        {
            // Replika više nije primarna: ako to ponovo postane, slanje nije pauzirano (db.md 6).
            _stormOutboxPaused = false;
        }
    }

    /// <summary>
    /// Svaka poruka iz <c>stormOutbox</c> ide orkestratoru i briše se kada odgovor bude Recorded ili
    /// Ignored (db.md 9). Neposlata poruka ne zadržava ostale.
    /// </summary>
    private async Task SendStormOutboxAsync(CancellationToken cancellationToken)
    {
        if (_stormOutboxPaused)
            return;

        IReliableDictionary<string, StormNotice> stormOutbox;
        KeyValuePair<string, StormNotice>[] messages;
        try
        {
            stormOutbox = await StateManager.GetOrAddAsync<IReliableDictionary<string, StormNotice>>(StormOutboxDictionary);
            using var tx = StateManager.CreateTransaction();
            messages = await ReadAllAsync(stormOutbox, tx, KeyValuePair.Create, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Čitanje stormOutbox nije uspjelo; ponavlja se u sljedećem otkucaju");
            return;
        }

        foreach (var (key, notice) in messages)
        {
            // Pauza se provjerava i poslije čitanja, pa se obavještenje upisano poslije nje sigurno ne šalje.
            if (_stormOutboxPaused)
                return;

            try
            {
                // Drugi servis se poziva van transakcije (tech.md 4).
                var result = await _proxies.Orchestrator<IDeliveryOrchestrator>(PartitionKeyHelper.ForOrder(notice.OrderId))
                    .NotifyStormAsync(notice, cancellationToken);

                using (var tx = StateManager.CreateTransaction())
                {
                    // Brisanje sa TryRemoveAsync (T16).
                    await stormOutbox.TryRemoveAsync(tx, key, LockTimeout, cancellationToken);
                    await tx.CommitAsync();
                }

                _logger.LogInformation(
                    "Obavještenje o zatvaranju {ClosureId} za {OrderId} poslato orkestratoru: {Outcome}; obrisano iz stormOutbox",
                    notice.ClosureId, notice.OrderId, result.Outcome);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex,
                    "Obavještenje o zatvaranju {ClosureId} za {OrderId} nije poslato; ponavlja se u sljedećem otkucaju",
                    notice.ClosureId, notice.OrderId);
            }
        }
    }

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

    public async Task<ConfirmEntryResult> ConfirmEntryAsync(string orderId, string sectorId, long slot,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(orderId);
        ArgumentException.ThrowIfNullOrEmpty(sectorId);

        var slots = await StateManager.GetOrAddAsync<IReliableDictionary<string, SlotCell>>(SlotsDictionary);

        using var tx = StateManager.CreateTransaction();

        // LockMode.Update: provjera čeka zatvaranje koje je isti red već zaključalo (tech.md 7).
        var cell = await slots.TryGetValueAsync(tx, Keys.SlotKey(sectorId, slot), LockMode.Update, LockTimeout,
            cancellationToken);

        ConfirmEntryResult result;
        if (cell.HasValue && cell.Value.ClosureId is { } closureId)
            result = new ConfirmEntryResult { Outcome = ConfirmEntryOutcome.Closed, ClosureId = closureId };
        else if (cell.HasValue && cell.Value.OrderId == orderId)
            result = new ConfirmEntryResult { Outcome = ConfirmEntryOutcome.Open };
        else
            result = new ConfirmEntryResult { Outcome = ConfirmEntryOutcome.NotReserved };

        _logger.LogInformation("ConfirmEntry {OrderId}, sektor {SectorId}, slot {Slot}: {Outcome}",
            orderId, sectorId, slot, result.Outcome);
        return result;
    }

    public async Task<CloseSectorResult> CloseSectorAsync(CloseSectorRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.ClosureId);
        ArgumentException.ThrowIfNullOrEmpty(request.SectorId);

        // Granica važi i za podrazumijevano trajanje iz konfiguracije (db.md 6).
        var slotCount = request.Slots ?? _settings.DefaultClosureSlots;
        ArgumentOutOfRangeException.ThrowIfLessThan(slotCount, 1, nameof(request.Slots));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(slotCount, CloseSectorRequest.MaxSlots, nameof(request.Slots));

        for (var attempt = 1; attempt <= MaxCloseAttempts; attempt++)
        {
            var result = await TryCloseSectorAsync(request, slotCount, cancellationToken);
            if (result is not null)
            {
                _logger.LogInformation(
                    "CloseSector {ClosureId}, sektor {SectorId}: {Outcome}, slotovi {FromSlot}-{ToSlot}, pogođenih narudžbi: {AffectedOrders}",
                    request.ClosureId, request.SectorId, result.Outcome, result.FromSlot, result.ToSlot, result.AffectedOrders);
                return result;
            }

            _logger.LogWarning(
                "CloseSector {ClosureId}, sektor {SectorId}: prvi slot je počeo tokom zaključavanja, pokušaj {Attempt} od {MaxAttempts}",
                request.ClosureId, request.SectorId, attempt, MaxCloseAttempts);
        }

        // Nema poslovnog ishoda: pozivalac smije ponoviti isti closureId (tech.md 4).
        throw new InvalidOperationException(
            $"Zatvaranje sektora {request.SectorId} nije uspjelo ni iz {MaxCloseAttempts}. pokušaja, jer je prvi slot svaki put počeo tokom zaključavanja.");
    }

    /// <summary>
    /// Jedna transakcija zatvaranja. Vraća null, bez upisa, ako je prvi slot počeo dok su se redovi
    /// zaključavali; tada se računa novi interval (tech.md 7). <paramref name="slotCount"/> je stvarno
    /// trajanje, zadato ili podrazumijevano.
    /// </summary>
    private async Task<CloseSectorResult?> TryCloseSectorAsync(CloseSectorRequest request, int slotCount,
        CancellationToken cancellationToken)
    {
        var slots = await StateManager.GetOrAddAsync<IReliableDictionary<string, SlotCell>>(SlotsDictionary);
        var closures = await StateManager.GetOrAddAsync<IReliableDictionary<string, Closure>>(ClosuresDictionary);
        var stormOutbox = await StateManager.GetOrAddAsync<IReliableDictionary<string, StormNotice>>(StormOutboxDictionary);

        using var tx = StateManager.CreateTransaction();

        // Redoslijed zaključavanja iz db.md 6: closures, slots rastućim redom slota, pa stormOutbox.
        var existing = await closures.TryGetValueAsync(tx, request.ClosureId, LockMode.Update, LockTimeout, cancellationToken);
        if (existing.HasValue)
            return ResultOf(CloseSectorOutcome.Existing, existing.Value);

        var slotBeforeLocking = _clock.CurrentSlot;
        var toLock = ClosureWindow.After(slotBeforeLocking, slotCount);

        var cells = new List<SlotCell>(slotCount);
        for (var slot = toLock.FromSlot; slot <= toLock.ToSlot; slot++)
        {
            var cell = await slots.TryGetValueAsync(tx, Keys.SlotKey(request.SectorId, slot), LockMode.Update,
                LockTimeout, cancellationToken);
            cells.Add(cell.HasValue ? cell.Value : new SlotCell { SectorId = request.SectorId, Slot = slot });
        }

        // Tek kada su svi redovi zaključani: slot koji je već počeo se ne zatvara (tech.md 7).
        var lockedAt = _clock.UtcNow;
        if (ClosureWindow.Plan(slotBeforeLocking, _clock.SlotOf(lockedAt), slotCount) is not { } window)
            return null;

        // Kod zatvaranja koja se preklapaju ostaje prvi ClosureId (db.md 6).
        foreach (var cell in cells.Where(c => c.ClosureId is null))
        {
            await slots.SetAsync(tx, Keys.SlotKey(cell.SectorId, cell.Slot), cell with { ClosureId = request.ClosureId },
                LockTimeout, cancellationToken);
        }

        // Obavještenje dobija svaka rezervacija u intervalu, i kada je red zatvoren ranije.
        var notices = new List<StormNotice>();
        foreach (var cell in cells)
        {
            if (cell.OrderId is not { } orderId || cell.Attempt is not { } attempt)
                continue;

            var notice = new StormNotice
            {
                ClosureId = request.ClosureId,
                OrderId = orderId,
                Attempt = attempt,
                SectorId = cell.SectorId,
                Slot = cell.Slot,
            };
            await stormOutbox.SetAsync(tx, Keys.StormNoticeKey(request.ClosureId, orderId), notice, LockTimeout, cancellationToken);
            notices.Add(notice);
        }

        var closure = new Closure
        {
            ClosureId = request.ClosureId,
            SectorId = request.SectorId,
            FromSlot = window.FromSlot,
            ToSlot = window.ToSlot,
            AffectedOrders = notices.Select(n => n.OrderId).Distinct().Count(),
            CreatedAt = lockedAt,
        };
        await closures.AddAsync(tx, request.ClosureId, closure, LockTimeout, cancellationToken);
        await tx.CommitAsync();

        // Jedan red po narudžbi, da se i pogođena narudžba nađe u logu po orderId-ju (tech.md 10).
        foreach (var notice in notices)
        {
            _logger.LogInformation(
                "CloseSector {ClosureId} pogađa {OrderId}, pokušaj {Attempt}, sektor {SectorId}, slot {Slot}",
                notice.ClosureId, notice.OrderId, notice.Attempt, notice.SectorId, notice.Slot);
        }

        return ResultOf(CloseSectorOutcome.Closed, closure);
    }

    private static CloseSectorResult ResultOf(CloseSectorOutcome outcome, Closure closure) => new()
    {
        Outcome = outcome,
        FromSlot = closure.FromSlot,
        ToSlot = closure.ToSlot,
        AffectedOrders = closure.AffectedOrders,
    };

    public async Task<Closure[]> GetClosuresAsync(string sectorId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(sectorId);

        var closures = await StateManager.GetOrAddAsync<IReliableDictionary<string, Closure>>(ClosuresDictionary);

        using var tx = StateManager.CreateTransaction();
        var all = await ReadAllAsync(closures, tx, (_, closure) => closure, cancellationToken);
        return all.Where(c => c.SectorId == sectorId).OrderByDescending(c => c.CreatedAt).ToArray();
    }

    public Task<SetStormOutboxPausedResult> SetStormOutboxPausedAsync(bool paused, CancellationToken cancellationToken)
    {
        // Van testnog režima pauza se odbija i ovdje, a ne samo u Client-u (tech.md 9).
        if (!_settings.TestMode)
            return Task.FromResult(new SetStormOutboxPausedResult { Outcome = SetStormOutboxPausedOutcome.NotTestMode });

        _stormOutboxPaused = paused;
        _logger.LogInformation("Slanje iz stormOutbox: pauzirano {Paused}", paused);
        return Task.FromResult(new SetStormOutboxPausedResult { Outcome = SetStormOutboxPausedOutcome.Ok });
    }

    public async Task<AirspaceServiceSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var slots = await StateManager.GetOrAddAsync<IReliableDictionary<string, SlotCell>>(SlotsDictionary);
        var releases = await StateManager.GetOrAddAsync<IReliableDictionary<string, ReleaseMark>>(ReleasesDictionary);
        var closures = await StateManager.GetOrAddAsync<IReliableDictionary<string, Closure>>(ClosuresDictionary);
        var stormOutbox = await StateManager.GetOrAddAsync<IReliableDictionary<string, StormNotice>>(StormOutboxDictionary);

        using var tx = StateManager.CreateTransaction();
        return new AirspaceServiceSnapshot
        {
            Slots = await ReadAllAsync(slots, tx, (_, cell) => cell, cancellationToken),
            Releases = await ReadAllAsync(releases, tx, (key, mark) => new ReleaseEntry { Key = key, Mark = mark },
                cancellationToken),
            Closures = await ReadAllAsync(closures, tx, (_, closure) => closure, cancellationToken),
            StormOutbox = await ReadAllAsync(stormOutbox, tx, (_, notice) => notice, cancellationToken),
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
