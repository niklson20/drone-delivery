using System.Runtime.Serialization;

namespace Domain;

// Zapisi OrderService-a (db.md 4).

/// <summary>Stanje narudžbe koje vidi korisnik (db.md 8).</summary>
public enum OrderStatus
{
    /// <summary>kreirana</summary>
    Created,

    /// <summary>u obradi</summary>
    Processing,

    /// <summary>u letu</summary>
    InFlight,

    /// <summary>isporučena</summary>
    Delivered,

    /// <summary>odbijena</summary>
    Rejected,

    /// <summary>otkazana</summary>
    Cancelled,

    /// <summary>vraćena</summary>
    Refunded,
}

/// <summary>Vrsta stavke u <c>ledger</c> (db.md 4).</summary>
public enum LedgerType
{
    Seed,
    Hold,
    Release,
    Charge,
    Refund,
    StormRefund,
}

/// <summary>
/// <c>accounts</c>: userId → Account. Raspoloživo = BalanceCents − HeldCents; blokada ne mijenja
/// BalanceCents, a naplata smanjuje oba polja.
/// </summary>
[DataContract]
public sealed record Account
{
    [DataMember] public required string UserId { get; init; }

    /// <summary>Stanje računa, u centima.</summary>
    [DataMember] public long BalanceCents { get; init; }

    /// <summary>Zbir trenutno blokiranih iznosa, u centima.</summary>
    [DataMember] public long HeldCents { get; init; }
}

/// <summary><c>orders</c>: orderId → Order.</summary>
[DataContract]
public sealed record Order
{
    [DataMember] public required string OrderId { get; init; }

    [DataMember] public required string UserId { get; init; }

    [DataMember] public int DestX { get; init; }

    [DataMember] public int DestY { get; init; }

    /// <summary>300 + 30 · d centi.</summary>
    [DataMember] public long PriceCents { get; init; }

    [DataMember] public OrderStatus Status { get; init; }

    /// <summary>Obavezan za odbijenu, otkazanu i vraćenu narudžbu (prd.md 5.5).</summary>
    [DataMember] public StopReason? Reason { get; init; }

    /// <summary>Samo uz Reason = TestFailure.</summary>
    [DataMember] public int? FailedStep { get; init; }

    [DataMember] public long HeldCents { get; init; }

    [DataMember] public long ChargedCents { get; init; }

    [DataMember] public long RefundedCents { get; init; }

    /// <summary>s0; poznat kada rezervacija uspije.</summary>
    [DataMember] public long? DepartureSlot { get; init; }

    [DataMember] public DateTime CreatedAt { get; init; }

    [DataMember] public DateTime UpdatedAt { get; init; }
}

/// <summary><c>ledger</c>: txId → LedgerEntry. Nepromjenljiv dnevnik svih novčanih operacija.</summary>
[DataContract]
public sealed record LedgerEntry
{
    /// <summary>txId iz <c>Keys</c>, npr. <c>{orderId}:charge</c> ili <c>seed:{userId}</c>.</summary>
    [DataMember] public required string TxId { get; init; }

    /// <summary>Narudžba stavke; null samo za Seed, koja ne pripada narudžbi.</summary>
    [DataMember] public string? OrderId { get; init; }

    [DataMember] public required string UserId { get; init; }

    [DataMember] public LedgerType Type { get; init; }

    /// <summary>Iznos operacije, u centima; uvijek pozitivan, a smjer određuje Type.</summary>
    [DataMember] public long AmountCents { get; init; }

    [DataMember] public DateTime At { get; init; }
}
