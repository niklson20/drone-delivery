using Domain;

namespace Client.Controllers;

/// <summary>Tijelo POST <c>/api/session</c>.</summary>
public sealed record SessionRequest(string? UserId);

/// <summary>Odgovor GET <c>/api/session</c>.</summary>
public sealed record SessionResponse(string UserId);

/// <summary>Odgovor GET <c>/api/account</c>: stanje − blokirano, u centima.</summary>
public sealed record AccountResponse(long AvailableCents);

/// <summary>Tijelo POST <c>/api/orders</c>; polje koje nedostaje daje 400 <c>invalid_destination</c>.</summary>
public sealed record OrderRequest(int? X, int? Y);

/// <summary>Odgovor 202 na POST <c>/api/orders</c>.</summary>
public sealed record OrderAccepted(string OrderId);

/// <summary>
/// Narudžba čija saga postoji, a korak 1 još nije završen (tech.md 3): stanje „kreirana", bez iznosa.
/// Polja imaju ista imena kao <c>OrderView</c>, pa forma oba odgovora čita isto.
/// </summary>
public sealed record PendingOrder
{
    public required string OrderId { get; init; }

    public int X { get; init; }

    public int Y { get; init; }

    public long? PriceCents { get; init; }

    public OrderStatus Status { get; init; } = OrderStatus.Created;

    public string StatusText { get; init; } = Reasons.StatusText(OrderStatus.Created);

    public StopReason? Reason { get; init; }

    public string? ReasonText { get; init; }

    public long? DepartureSlot { get; init; }

    public DateTime? ExpectedDeliveryAt { get; init; }

    public DateTime CreatedAt { get; init; }
}
