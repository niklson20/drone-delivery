using System.Globalization;
using System.Text.Json;
using Contracts;
using Domain;
using Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace Client.Controllers;

/// <summary>
/// Narudžbe prijavljenog korisnika (tech.md 3). Korisnik se uzima iz kolačića, a tuđa narudžba daje
/// 404, kao i nepostojeća. Client ne ponavlja pozive (T6): izuzetak pri pozivu servisa daje 503
/// <c>unavailable</c>, a korisnik ponovo šalje isti zahtjev, sa istim ključem.
/// </summary>
[ApiController]
[Route("api/orders")]
public sealed class OrdersController : ControllerBase
{
    private const string IdempotencyKeyHeader = "Idempotency-Key";
    private const string FailStepHeader = "X-Fail-Step";
    private const string ReserveDelayHeader = "X-Reserve-Delay-Ms";
    private const string DepartureDelayHeader = "X-Departure-Delay-Slots";

    private readonly Proxies _proxies;
    private readonly AppSettings _settings;
    private readonly ILogger<OrdersController> _logger;

    public OrdersController(Proxies proxies, AppSettings settings, ILogger<OrdersController> logger)
    {
        _proxies = proxies;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>
    /// Pokreće sagu. Unos se provjerava ovdje, preko <see cref="Keys"/> i <see cref="RoutePlanner"/>, pa se uz
    /// neispravan unos saga ne pravi (P2). 202 znači da je saga trajno zapisana; isti ključ ponovo daje isti orderId.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Create(CancellationToken cancellationToken)
    {
        var userId = Session.UserOf(Request);
        if (userId is null)
            return ApiErrors.Unauthorized();

        var key = Request.Headers[IdempotencyKeyHeader].ToString();
        if (!Keys.IsValidIdempotencyKey(key))
            return ApiErrors.InvalidKey();

        var body = await ReadOrderAsync(cancellationToken);
        if (body is not { X: { } x, Y: { } y } || !RoutePlanner.Plan(new Sector(x, y)).IsOk)
            return ApiErrors.InvalidDestination();

        var request = new StartRequest { OrderId = Keys.OrderId(userId, key), UserId = userId, DestX = x, DestY = y };
        if (_settings.TestMode)
        {
            if (!TryReadTestHeader(FailStepHeader, Reasons.MinFailStep, Reasons.MaxFailStep, out var failStep)
                || !TryReadTestHeader(ReserveDelayHeader, 0, StartRequest.MaxReserveDelayMs, out var reserveDelayMs)
                || !TryReadTestHeader(DepartureDelayHeader, 0, StartRequest.MaxDepartureDelaySlots, out var departureDelaySlots))
                return ApiErrors.InvalidTestHeader();

            request = request with
            {
                FailStep = failStep, ReserveDelayMs = reserveDelayMs, DepartureDelaySlots = departureDelaySlots,
            };
        }

        var orderId = request.OrderId;
        StartResult result;
        try
        {
            result = await _proxies.Orchestrator<IDeliveryOrchestrator>(PartitionKeyHelper.ForOrder(orderId))
                .StartAsync(request, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Start {OrderId} nije uspio", orderId);
            return ApiErrors.Unavailable();
        }

        _logger.LogInformation("Narudžba {OrderId}: {Outcome}", orderId, result.Outcome);
        return result.Outcome switch
        {
            StartOutcome.Created or StartOutcome.Existing => Accepted($"/api/orders/{orderId}", new OrderAccepted(orderId)),
            StartOutcome.KeyConflict => ApiErrors.KeyConflict(),
            StartOutcome.InvalidDestination => ApiErrors.InvalidDestination(),
            _ => throw new InvalidOperationException($"Nepoznat ishod Start: {result.Outcome}."),
        };
    }

    /// <summary>Lista se čita samo iz OrderService-a, od najnovije (tech.md 3).</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var userId = Session.UserOf(Request);
        if (userId is null)
            return ApiErrors.Unauthorized();

        try
        {
            var orders = await _proxies.OrderService<IOrderQueries>(PartitionKeyHelper.ForAccount(userId))
                .ListOrdersAsync(userId, cancellationToken);
            return Ok(orders);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Lista narudžbi nije pročitana");
            return ApiErrors.Unavailable();
        }
    }

    /// <summary>
    /// Prvo OrderService; ako narudžba još ne postoji, jer korak 1 nije završen, saga korisnika daje stanje
    /// „kreirana", bez iznosa (tech.md 3). orderId koji nije u obliku iz db.md 3 ne može postojati, pa daje 404.
    /// </summary>
    [HttpGet("{orderId}")]
    public async Task<IActionResult> Get(string orderId, CancellationToken cancellationToken)
    {
        var userId = Session.UserOf(Request);
        if (userId is null)
            return ApiErrors.Unauthorized();
        if (!Keys.IsValidOrderId(orderId))
            return ApiErrors.NotFound();

        try
        {
            var order = await _proxies.OrderService<IOrderQueries>(PartitionKeyHelper.ForAccount(userId))
                .GetOrderAsync(userId, orderId, cancellationToken);
            if (order is not null)
                return Ok(order);

            var saga = await _proxies.Orchestrator<ISagaQueries>(PartitionKeyHelper.ForOrder(orderId))
                .GetSagaAsync(orderId, userId, cancellationToken);
            if (saga is null)
                return ApiErrors.NotFound();

            return Ok(new PendingOrder { OrderId = orderId, X = saga.DestX, Y = saga.DestY, CreatedAt = saga.CreatedAt });
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Čitanje narudžbe {OrderId} nije uspjelo", orderId);
            return ApiErrors.Unavailable();
        }
    }

    /// <summary>
    /// Potvrda otkazivanja, sa <c>Idempotency-Key</c> (tech.md 3). Orkestrator upisuje signal, a ishodi su iz
    /// db.md 7: 202 kada je otkazivanje prihvaćeno ili je korisnik narudžbu već otkazao, 404 za tuđu i
    /// nepostojeću narudžbu, 409 <c>too_late</c> poslije polijetanja i 409 <c>already_finished</c> za narudžbu
    /// koja je završena ili se zaustavlja iz drugog razloga.
    /// </summary>
    [HttpPost("{orderId}/cancel")]
    public async Task<IActionResult> Cancel(string orderId, CancellationToken cancellationToken)
    {
        var userId = Session.UserOf(Request);
        if (userId is null)
            return ApiErrors.Unauthorized();

        var key = Request.Headers[IdempotencyKeyHeader].ToString();
        if (!Keys.IsValidIdempotencyKey(key))
            return ApiErrors.InvalidKey();

        // orderId koji nije u obliku iz db.md 3 ne može postojati, kao i kod čitanja.
        if (!Keys.IsValidOrderId(orderId))
            return ApiErrors.NotFound();

        RequestCancelResult result;
        try
        {
            result = await _proxies.Orchestrator<IDeliveryOrchestrator>(PartitionKeyHelper.ForOrder(orderId))
                .RequestCancelAsync(orderId, userId, key, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Otkazivanje {OrderId} nije uspjelo", orderId);
            return ApiErrors.Unavailable();
        }

        _logger.LogInformation("Otkazivanje {OrderId}: {Outcome}", orderId, result.Outcome);
        return result.Outcome switch
        {
            RequestCancelOutcome.Accepted => Accepted(),
            RequestCancelOutcome.NotFound => ApiErrors.NotFound(),
            RequestCancelOutcome.TooLate => ApiErrors.TooLate(),
            RequestCancelOutcome.AlreadyFinished => ApiErrors.AlreadyFinished(),
            _ => throw new InvalidOperationException($"Nepoznat ishod RequestCancel: {result.Outcome}."),
        };
    }

    /// <summary>
    /// Testno zaglavlje (tech.md 9). Zaglavlje koje nije poslato daje null. Inače mora imati tačno jednu
    /// vrijednost, cijeli broj u opsegu; prazna vrijednost, više vrijednosti ili tekst nisu ispravni.
    /// </summary>
    private bool TryReadTestHeader(string name, int min, int max, out int? value)
    {
        value = null;
        if (!Request.Headers.TryGetValue(name, out var values))
            return true;

        if (values.Count != 1
            || !int.TryParse(values[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
            || parsed < min || parsed > max)
            return false;

        value = parsed;
        return true;
    }

    /// <summary>Tijelo <c>{ x, y }</c>, ili null kada nedostaje ili nije ispravan JSON (tada 400 <c>invalid_destination</c>).</summary>
    private async Task<OrderRequest?> ReadOrderAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await Request.ReadFromJsonAsync<OrderRequest>(cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
