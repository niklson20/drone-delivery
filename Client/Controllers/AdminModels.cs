using Domain;

namespace Client.Controllers;

/// <summary>Tijelo svake greške (tech.md 3): kod greške i tekst za korisnika.</summary>
public sealed record ApiError(string Error, string Message);

/// <summary>Tijelo POST <c>/api/admin/storm-outbox</c>; tijelo bez ispravnog <c>paused</c> znači false.</summary>
public sealed record StormOutboxRequest(bool Paused);

/// <summary>
/// Tijelo POST <c>/api/admin/closures</c>. <c>slots</c> nije obavezan: bez njega važi podrazumijevano trajanje
/// AirspaceService-a. Svako drugo polje koje nedostaje daje 400 <c>invalid_destination</c>.
/// </summary>
public sealed record ClosureRequest(string? ClosureId, int? X, int? Y, int? Slots);

/// <summary>Odgovor GET <c>/api/admin/partition-key</c>.</summary>
public sealed record PartitionKeyResponse(long Key);

/// <summary>Odgovor GET <c>/api/admin/state</c> (tech.md 3). Zapisi su iz <c>Domain</c>, bez izmjene.</summary>
public sealed record AdminState
{
    public long CurrentSlot { get; init; }

    public int SlotSeconds { get; init; }

    public bool TestMode { get; init; }

    /// <summary>Računi sa stanjem i blokiranim iznosom, po userId.</summary>
    public required Account[] Accounts { get; init; }

    /// <summary>Dronovi sa stanjem, narudžbom i FreeAtSlot, po droneId.</summary>
    public required Drone[] Drones { get; init; }

    /// <summary>Redovi u <c>slots</c> za tekući i buduće slotove.</summary>
    public required SlotCell[] ActiveSlots { get; init; }

    public int OrderCount { get; init; }

    public int ActiveSagaCount { get; init; }
}

/// <summary>Odgovor GET <c>/api/admin/invariants</c> (tech.md 3 i 10).</summary>
public sealed record InvariantsResponse
{
    /// <summary>true samo ako nije bilo aktivnih saga ni prije, ni poslije, ni u samom snimku.</summary>
    public bool Final { get; init; }

    public int ActiveSagasBefore { get; init; }

    public int ActiveSagasAfter { get; init; }

    /// <summary>Tekući slot u trenutku snimanja.</summary>
    public long CurrentSlot { get; init; }

    public DateTime CheckedAt { get; init; }

    /// <summary>Kršenja iz checker-a, bez izmjene; ispisuju se i kada rezultat nije konačan.</summary>
    public required Violation[] Violations { get; init; }
}

/// <summary>Odgovor GET <c>/api/admin/metrics</c> (tech.md 10): T i polja iz <see cref="MetricsResult"/>.</summary>
public sealed record MetricsResponse
{
    public int SlotSeconds { get; init; }

    /// <summary>Granica intervala koja nije zadata je null.</summary>
    public DateTime? From { get; init; }

    public DateTime? To { get; init; }

    public int Total { get; init; }

    public int Decided { get; init; }

    public int Delivered { get; init; }

    public int Cancelled { get; init; }

    public int Refunded { get; init; }

    public required IReadOnlyDictionary<StopReason, int> RejectedByReason { get; init; }

    public int Active { get; init; }

    /// <summary>null kada nema odlučenih saga ili je trajanje 0.</summary>
    public double? ThroughputPerMinute { get; init; }

    /// <summary>null kada nema odlučenih saga.</summary>
    public double? P95Ms { get; init; }
}
