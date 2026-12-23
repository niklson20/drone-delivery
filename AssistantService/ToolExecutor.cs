using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Contracts;
using Domain;
using Microsoft.Extensions.Logging;

namespace AssistantService;

/// <summary>
/// Izvršava tri alata nad podacima za čitanje (tech.md 8.2). Naziv i argumente bira model, pa se
/// provjeravaju prije izvršenja; userId dolazi samo iz sesije.
/// </summary>
public sealed class ToolExecutor : IToolExecutor
{
    private const string OrderNotFound = "narudžba nije pronađena";

    // Naša slova i znak € ostaju čitljivi; rezultat ide samo u JSON zahtjev, nikad u HTML.
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IAssistantData _data;
    private readonly ISlotClock _clock;
    private readonly ILogger _logger;

    public ToolExecutor(IAssistantData data, ISlotClock clock, ILogger logger)
    {
        _data = data;
        _clock = clock;
        _logger = logger;
    }

    public async Task<ToolResult> RunAsync(
        string name, string arguments, string userId, CancellationToken cancellationToken)
    {
        if (!AssistantTools.IsKnown(name))
            return Error(name, "nepoznat alat");

        if (!TryReadOrderId(arguments, out var orderId))
            return Error(name, "neispravan broj narudžbe");

        try
        {
            var order = orderId is null
                ? (await _data.ListOrdersAsync(userId, cancellationToken)).MaxBy(o => o.CreatedAt)
                : await _data.GetOrderAsync(userId, orderId, cancellationToken);

            _logger.LogInformation("Asistent: alat {Tool}, narudžba {OrderId}, pronađena {Found}",
                name, order?.OrderId ?? orderId, order is not null);

            if (order is null)
            {
                return name == AssistantTools.CancelOrder
                    ? NotPossible(OrderNotFound)
                    : Json(new { found = false, message = orderId is null ? "korisnik nema narudžbi" : OrderNotFound });
            }

            return name switch
            {
                AssistantTools.GetOrderStatus => DescribeStatus(order),
                AssistantTools.ExplainDelay => await ExplainDelayAsync(order, userId, cancellationToken),
                _ => await ProposeCancelAsync(order, userId, cancellationToken),
            };
        }
        catch (Exception ex)
        {
            // Otkazan poziv ili istek roka cijele poruke obrađuje petlja; sve ostalo je greška alata.
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogWarning(ex, "Asistent: alat {Tool} nije uspio, narudžba {OrderId}", name, orderId);
            return DataUnavailable();
        }
    }

    private static ToolResult DescribeStatus(OrderView order) => Json(new
    {
        found = true,
        orderId = order.OrderId,
        destination = FormatSector(DestinationOf(order)),
        status = order.StatusText,
        reason = order.ReasonText,
        expectedDelivery = order.ExpectedDeliveryAt is { } at ? FormatTime(at) : null,
        price = FormatPrice(order.PriceCents),
    });

    private async Task<ToolResult> ExplainDelayAsync(
        OrderView order, string userId, CancellationToken cancellationToken)
    {
        var saga = await _data.GetSagaAsync(order.OrderId, userId, cancellationToken);
        if (saga is null)
        {
            // Narudžbu upisuje saga, pa ova nedosljednost znači grešku u podacima.
            _logger.LogError("Asistent: narudžba {OrderId} nema sagu", order.OrderId);
            return DataUnavailable();
        }

        var closures = await ReadRouteClosuresAsync(order, saga, cancellationToken);
        return Json(new
        {
            found = true,
            status = order.StatusText,
            reason = order.ReasonText ?? StopReasonText(saga),
            failedAttempts = saga.FailedAttempts.Select(failed => new
            {
                attempt = failed.Attempt,
                sector = FormatSector(Sector.Parse(failed.SectorId)),
                time = FormatTime(_clock.SlotStart(failed.Slot)),
                cause = CauseText(failed.Cause),
            }),
            closures = closures.Select(closure => new
            {
                sector = FormatSector(Sector.Parse(closure.SectorId)),
                from = FormatTime(_clock.SlotStart(closure.FromSlot)),
                // ToSlot je uključen, pa se sektor otvara na početku sljedećeg slota.
                to = FormatTime(_clock.SlotStart(closure.ToSlot + 1)),
                since = FormatTime(closure.CreatedAt),
            }),
        });
    }

    /// <summary>
    /// Zatvaranja sektora rute koja se preklapaju sa slotovima od s0 prvog pokušaja do kraja leta iz
    /// posljednjeg (tech.md 8.2). Prije prvog pokušaja rezervacije nema ih.
    /// </summary>
    private async Task<Closure[]> ReadRouteClosuresAsync(
        OrderView order, SagaView saga, CancellationToken cancellationToken)
    {
        if (saga.DepartureSlot is not { } lastDeparture)
            return [];

        var destination = DestinationOf(order);
        var route = RoutePlanner.Plan(destination).Plan?.SectorIds()
            ?? throw new InvalidOperationException($"Narudžba {order.OrderId} ima odredište bez rute.");

        var firstDeparture = lastDeparture;
        if (saga.FailedAttempts.MinBy(failed => failed.Attempt) is { } first)
            firstDeparture = first.Slot - Array.IndexOf(route, first.SectorId);
        var lastSlot = FlightMath.LastFlightSlot(lastDeparture, route.Length);

        var bySector = await Task.WhenAll(
            route.Select(sectorId => _data.GetClosuresAsync(sectorId, cancellationToken)));
        return bySector
            .SelectMany(closures => closures)
            .Where(closure => closure.ToSlot >= firstDeparture && closure.FromSlot <= lastSlot)
            .ToArray();
    }

    /// <summary>Samo prijedlog; uslovi su isti kao za RequestCancel, koji ih provjerava ponovo (db.md 7).</summary>
    private async Task<ToolResult> ProposeCancelAsync(
        OrderView order, string userId, CancellationToken cancellationToken)
    {
        var saga = await _data.GetSagaAsync(order.OrderId, userId, cancellationToken);
        switch (saga?.State)
        {
            case null:
                return NotPossible(OrderNotFound);
            case SagaState.Done or SagaState.Compensating:
                return NotPossible("narudžba je već završena");
            case SagaState.TakingOff or SagaState.InFlight or SagaState.StormReturning:
                return NotPossible("dron je već poletio");
        }

        var result = Json(new
        {
            possible = true,
            orderId = order.OrderId,
            destination = FormatSector(DestinationOf(order)),
            price = FormatPrice(order.PriceCents),
        });
        return result with
        {
            Proposal = new CancelProposal
            {
                OrderId = order.OrderId,
                X = order.X,
                Y = order.Y,
                PriceCents = order.PriceCents,
            },
        };
    }

    /// <summary>orderId iz argumenata modela; izostavljen ili null znači posljednja narudžba. Ostala polja se zanemaruju.</summary>
    private static bool TryReadOrderId(string arguments, out string? orderId)
    {
        orderId = null;
        if (string.IsNullOrWhiteSpace(arguments))
            return true;

        try
        {
            using var document = JsonDocument.Parse(arguments);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            if (!document.RootElement.TryGetProperty(AssistantTools.OrderIdArgument, out var value)
                || value.ValueKind == JsonValueKind.Null)
                return true;
            if (value.ValueKind != JsonValueKind.String)
                return false;

            orderId = value.GetString();
            return Keys.IsValidOrderId(orderId);
        }
        // Redom: nije JSON; neispravan Unicode u tekstu ili u nizu.
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Razlog dok se saga još zaustavlja, a narudžba ga nema. Za TestFailure ga daje tek narudžba,
    /// jer SagaView nema broj koraka.
    /// </summary>
    private static string? StopReasonText(SagaView saga) =>
        saga.StopReason is { } reason and not StopReason.TestFailure ? Reasons.Text(reason) : null;

    private static string CauseText(ReserveOutcome cause) => cause switch
    {
        ReserveOutcome.Taken => "zauzet",
        ReserveOutcome.Closed => "zatvoren",
        ReserveOutcome.SlotStarted or ReserveOutcome.AlreadyReleased => "propušten polazak",
        _ => throw new ArgumentOutOfRangeException(nameof(cause), cause, "Nije uzrok neuspjelog pokušaja."),
    };

    private static Sector DestinationOf(OrderView order) => new(order.X, order.Y);

    private static string FormatSector(Sector sector) =>
        string.Create(CultureInfo.InvariantCulture, $"({sector.X}, {sector.Y})");

    /// <summary>Lokalno vrijeme servera, jer su korisnik i klaster na istom računaru (tech.md 8.2).</summary>
    private static string FormatTime(DateTime utc) =>
        utc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string FormatPrice(long cents) =>
        string.Create(CultureInfo.InvariantCulture, $"{cents / 100},{cents % 100:D2} €");

    private static ToolResult NotPossible(string reason) => Json(new { possible = false, reason });

    private static ToolResult DataUnavailable() => Json(new { error = "podaci trenutno nisu dostupni" });

    private ToolResult Error(string name, string error)
    {
        _logger.LogWarning("Asistent: alat {Tool} odbijen, {Error}", AssistantTools.LogName(name), error);
        return Json(new { error });
    }

    private static ToolResult Json(object value) => new(JsonSerializer.Serialize(value, JsonOptions));
}
