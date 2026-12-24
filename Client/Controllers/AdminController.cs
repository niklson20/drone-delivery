using System.Globalization;
using System.Text.Json;
using Contracts;
using Domain;
using Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace Client.Controllers;

/// <summary>
/// Admin rute za skripte (tech.md 3): seed, zatvaranje sektora, stanje sistema, checker, metrike, ključ particije, saga
/// i pauza slanja iz <c>stormOutbox</c>. Nemaju sesiju, jer ih koriste samo skripte na lokalnom klasteru. Client ne ponavlja pozive (tech.md 4);
/// izuzetak pri pozivu servisa daje 503 <c>unavailable</c>, a skripta može ponoviti zahtjev.
/// </summary>
[ApiController]
[Route("api/admin")]
public sealed class AdminController : ControllerBase
{
    /// <summary>ISO 8601 sa datumom i vremenom do sekunde; dio sekunde i vremenska zona nisu obavezni.</summary>
    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK";

    private readonly Proxies _proxies;
    private readonly SnapshotCollector _snapshots;
    private readonly ISlotClock _clock;
    private readonly AppSettings _settings;
    private readonly ILogger<AdminController> _logger;

    public AdminController(
        Proxies proxies, SnapshotCollector snapshots, ISlotClock clock, AppSettings settings, ILogger<AdminController> logger)
    {
        _proxies = proxies;
        _snapshots = snapshots;
        _clock = clock;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>
    /// Početno stanje (db.md 12): <c>SeedAccountAsync</c> za svakog od 11 korisnika i <c>SeedAsync</c>
    /// za sve 4 zone (tech.md 4). Ponovljen seed ne mijenja ništa, pa se zahtjev smije ponoviti.
    /// </summary>
    [HttpPost("seed")]
    public async Task<IActionResult> Seed(CancellationToken cancellationToken)
    {
        var accounts = World.UserIds.Select(userId =>
            _proxies.OrderService<IOrderService>(PartitionKeyHelper.ForAccount(userId))
                .SeedAccountAsync(userId, World.InitialBalanceOf(userId), cancellationToken));
        var zones = Enumerable.Range(0, World.ZoneCount).Select(zone =>
            _proxies.DroneZone<IDroneService>(Keys.ZoneId(zone)).SeedAsync(cancellationToken));

        try
        {
            await Task.WhenAll(accounts.Concat(zones));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Seed nije uspio");
            return Unavailable();
        }

        _logger.LogInformation("Seed završen: {AccountCount} računa, {ZoneCount} zona", World.UserCount, World.ZoneCount);
        return Ok();
    }

    /// <summary>
    /// Zatvaranje sektora od sljedećeg slota (tech.md 3 i 7). Client samo prosljeđuje zahtjev particiji sektora,
    /// a odgovor je interval slotova. Zahtjev bez <c>slots</c> prosljeđuje se sa null, pa trajanje određuje AirspaceService.
    /// Isti closureId ponovo daje isti interval, pa se zahtjev poslije 503 smije ponoviti.
    /// </summary>
    [HttpPost("closures")]
    public async Task<IActionResult> Closures(CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync<ClosureRequest>(cancellationToken);
        if (body is not { X: { } x, Y: { } y, Slots: null or (>= 1 and <= CloseSectorRequest.MaxSlots) }
            || !Guid.TryParse(body.ClosureId, out var closure)
            || !new Sector(x, y).IsInGrid)
        {
            return BadRequest(new ApiError("invalid_destination",
                $"Zatvaranje traži closureId kao GUID, x i y od 0 do 9, a slots, ako je zadat, od 1 do {CloseSectorRequest.MaxSlots}."));
        }

        var request = new CloseSectorRequest
        {
            ClosureId = Keys.ClosureId(closure),
            SectorId = Keys.SectorId(new Sector(x, y)),
            Slots = body.Slots,
        };
        CloseSectorResult result;
        try
        {
            result = await _proxies.Airspace<IAirspaceService>(PartitionKeyHelper.ForSector(request.SectorId))
                .CloseSectorAsync(request, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Zatvaranje {ClosureId}, sektor {SectorId} nije uspjelo", request.ClosureId, request.SectorId);
            return Unavailable();
        }

        _logger.LogInformation("Zatvaranje {ClosureId}, sektor {SectorId}: {Outcome}, slotovi {FromSlot}-{ToSlot}",
            request.ClosureId, request.SectorId, result.Outcome, result.FromSlot, result.ToSlot);
        return Ok(result);
    }

    /// <summary>
    /// Stanje sistema iz spojenog snimka svih particija (<see cref="SnapshotCollector"/>).
    /// <c>activeSlots</c> su redovi u <c>slots</c> za tekući i buduće slotove.
    /// </summary>
    [HttpGet("state")]
    public async Task<IActionResult> State(CancellationToken cancellationToken)
    {
        SystemSnapshot snapshot;
        try
        {
            snapshot = await _snapshots.CollectAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Snimak stanja nije uspio");
            return Unavailable();
        }

        return Ok(new AdminState
        {
            CurrentSlot = snapshot.CurrentSlot,
            SlotSeconds = _settings.SlotSeconds,
            TestMode = _settings.TestMode,
            Accounts = snapshot.Accounts.OrderBy(a => a.UserId, StringComparer.Ordinal).ToArray(),
            Drones = snapshot.Drones.OrderBy(d => d.DroneId, StringComparer.Ordinal).ToArray(),
            ActiveSlots = snapshot.Slots
                .Where(s => s.Slot >= snapshot.CurrentSlot)
                .OrderBy(s => s.Slot)
                .ThenBy(s => s.SectorId, StringComparer.Ordinal)
                .ToArray(),
            OrderCount = snapshot.Orders.Length,
            ActiveSagaCount = snapshot.ActiveSagaCount,
        });
    }

    /// <summary>
    /// Checker nad snimkom svih particija (tech.md 10). Snimak nije atomski, pa se broj aktivnih saga čita
    /// prije i poslije njega; rezultat je konačan samo ako je oba puta 0, i ako je 0 u samom snimku (db.md 11).
    /// </summary>
    [HttpGet("invariants")]
    public async Task<IActionResult> Invariants(CancellationToken cancellationToken)
    {
        int before, after;
        SystemSnapshot snapshot;
        try
        {
            before = await _snapshots.CountActiveSagasAsync(cancellationToken);
            snapshot = await _snapshots.CollectAsync(cancellationToken);
            after = await _snapshots.CountActiveSagasAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Snimak za checker nije uspio");
            return Unavailable();
        }

        var result = InvariantChecker.Check(snapshot);
        return Ok(new InvariantsResponse
        {
            Final = before == 0 && after == 0 && result.IsFinal,
            ActiveSagasBefore = before,
            ActiveSagasAfter = after,
            CurrentSlot = snapshot.CurrentSlot,
            CheckedAt = _clock.UtcNow,
            Violations = result.Violations,
        });
    }

    /// <summary>
    /// Metrike iz saga svih particija orkestratora (tech.md 10), za sage kreirane u intervalu [from, to).
    /// Parametar koji nije zadat znači da ta strana intervala nije ograničena.
    /// </summary>
    [HttpGet("metrics")]
    public async Task<IActionResult> GetMetrics(
        [FromQuery] string? from, [FromQuery] string? to, CancellationToken cancellationToken)
    {
        if (!TryParseTime(from, out var fromUtc) || !TryParseTime(to, out var toUtc) || fromUtc >= toUtc)
        {
            return BadRequest(new ApiError("invalid_interval",
                "from i to moraju biti vremena u obliku ISO 8601, npr. 2026-12-23T14:00:00Z, a from mora biti prije to."));
        }

        Saga[] sagas;
        try
        {
            sagas = await _snapshots.CollectSagasAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Čitanje saga za metrike nije uspjelo");
            return Unavailable();
        }

        var metrics = Metrics.Compute(sagas, fromUtc, toUtc);
        return Ok(new MetricsResponse
        {
            SlotSeconds = _settings.SlotSeconds,
            From = metrics.From,
            To = metrics.To,
            Total = metrics.Total,
            Decided = metrics.Decided,
            Delivered = metrics.Delivered,
            Cancelled = metrics.Cancelled,
            Refunded = metrics.Refunded,
            RejectedByReason = metrics.RejectedByReason,
            Active = metrics.Active,
            ThroughputPerMinute = metrics.ThroughputPerMinute,
            P95Ms = metrics.P95Ms,
        });
    }

    /// <summary>Ključ particije AirspaceService-a za sektor, za failover skriptu (tech.md 11).</summary>
    [HttpGet("partition-key")]
    public IActionResult PartitionKey([FromQuery] string? sectorId)
    {
        if (!Sector.TryParse(sectorId, out var sector))
            return BadRequest(new ApiError("invalid_destination", "Sektor mora biti u obliku x-y, sa x i y od 0 do 9."));

        return Ok(new PartitionKeyResponse(PartitionKeyHelper.ForSector(Keys.SectorId(sector))));
    }

    /// <summary>
    /// <c>SagaView</c> bez provjere vlasnika, za skripte (tech.md 3). orderId koji nije u obliku iz db.md 3
    /// ne može imati sagu, pa daje 404 kao i nepostojeća saga.
    /// </summary>
    [HttpGet("sagas/{orderId}")]
    public async Task<IActionResult> Saga(string orderId, CancellationToken cancellationToken)
    {
        if (!Keys.IsValidOrderId(orderId))
            return NotFoundError();

        SagaView? saga;
        try
        {
            saga = await _proxies.Orchestrator<IDeliveryOrchestrator>(PartitionKeyHelper.ForOrder(orderId))
                .GetSagaForAdminAsync(orderId, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Čitanje sage {OrderId} nije uspjelo", orderId);
            return Unavailable();
        }

        return saga is null ? NotFoundError() : Ok(saga);
    }

    /// <summary>
    /// Pauza i nastavak slanja iz <c>stormOutbox</c>, samo u testnom režimu (tech.md 3 i 9). Van testnog režima
    /// Client odmah vraća 409 <c>not_test_mode</c>. Inače poziva <c>SetStormOutboxPausedAsync</c> na svim
    /// particijama AirspaceService-a; NotTestMode sa bilo koje od njih takođe daje 409.
    /// </summary>
    [HttpPost("storm-outbox")]
    public async Task<IActionResult> StormOutbox(CancellationToken cancellationToken)
    {
        if (!_settings.TestMode)
            return ApiErrors.NotTestMode();

        var paused = (await ReadBodyAsync<StormOutboxRequest>(cancellationToken))?.Paused ?? false;
        SetStormOutboxPausedResult[] results;
        try
        {
            var keys = await _proxies.Int64PartitionKeysAsync(Proxies.AirspaceServiceUri);
            results = await Task.WhenAll(keys.Select(key =>
                _proxies.Airspace<IAirspaceService>(key).SetStormOutboxPausedAsync(paused, cancellationToken)));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Pauza slanja iz stormOutbox nije postavljena");
            return Unavailable();
        }

        if (results.Any(r => r.Outcome == SetStormOutboxPausedOutcome.NotTestMode))
            return ApiErrors.NotTestMode();

        _logger.LogInformation("Slanje iz stormOutbox: pauzirano {Paused}", paused);
        return Ok();
    }

    /// <summary>Vrijeme u UTC-u, ili null kada parametar nije zadat; bez vremenske zone se tumači kao UTC.</summary>
    private static bool TryParseTime(string? text, out DateTime? utc)
    {
        utc = null;
        if (string.IsNullOrEmpty(text))
            return true;
        if (!DateTime.TryParseExact(text, TimeFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return false;

        utc = parsed;
        return true;
    }

    /// <summary>Tijelo zahtjeva, ili null kada nedostaje ili nije ispravan JSON.</summary>
    private async Task<T?> ReadBodyAsync<T>(CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await Request.ReadFromJsonAsync<T>(cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private NotFoundObjectResult NotFoundError() =>
        NotFound(new ApiError("not_found", "Narudžba nije pronađena."));

    private ObjectResult Unavailable() =>
        StatusCode(StatusCodes.Status503ServiceUnavailable,
            new ApiError("unavailable", "Servis trenutno nije dostupan. Pokušajte ponovo."));
}
