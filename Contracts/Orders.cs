using System.Runtime.Serialization;
using Domain;
using Microsoft.ServiceFabric.Services.Remoting;

namespace Contracts;

// OrderService (tech.md 4, db.md 4): particija ForAccount(userId).

/// <summary>Glavni interfejs OrderService-a: računi, narudžbe i novac.</summary>
public interface IOrderService : IService
{
    /// <summary>Početno stanje računa; ponovljen seed ne dodaje novac.</summary>
    Task<SeedResult> SeedAccountAsync(string userId, long cents, CancellationToken cancellationToken);

    /// <summary>Korak 1: narudžba i blokada iznosa.</summary>
    Task<CreateAndHoldResult> CreateAndHoldAsync(CreateOrderRequest request, CancellationToken cancellationToken);

    /// <summary>Prelaz stanja narudžbe po <c>OrderTransitions</c>.</summary>
    Task<SetStatusResult> SetStatusAsync(string userId, string orderId, OrderStatus status, CancellationToken cancellationToken);

    /// <summary>Korak 4: naplata blokiranog iznosa i upis s0.</summary>
    Task<ChargeResult> ChargeAsync(string userId, string orderId, long departureSlot, CancellationToken cancellationToken);

    /// <summary>Kompenzacija koraka 4: povrat naplaćenog iznosa.</summary>
    Task<RefundChargeResult> RefundChargeAsync(string userId, string orderId, CancellationToken cancellationToken);

    /// <summary>Povrat poslije prekida leta zbog oluje; narudžba postaje vraćena.</summary>
    Task<StormRefundResult> StormRefundAsync(string userId, string orderId, CancellationToken cancellationToken);

    /// <summary>Konačno stanje narudžbe koja nije poletjela; oslobađa blokadu ako postoji.</summary>
    Task<FinishUnflownResult> FinishUnflownAsync(FinishRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Raspoloživo = stanje − blokirano, u centima; 0 za korisnika bez računa. Nije u <see cref="IOrderQueries"/>,
    /// pa ga AssistantService ne može pročitati (tech.md 4).
    /// </summary>
    Task<long> GetAvailableCentsAsync(string userId, CancellationToken cancellationToken);

    /// <summary>Svi računi, narudžbe i <c>ledger</c> ove particije, za checker (db.md 11).</summary>
    Task<OrderServiceSnapshot> GetSnapshotAsync(CancellationToken cancellationToken);
}

/// <summary>Čitanje narudžbi korisnika; ništa ne mijenja.</summary>
public interface IOrderQueries : IService
{
    /// <summary>Narudžba korisnika, ili null za tuđu i nepostojeću.</summary>
    Task<OrderView?> GetOrderAsync(string userId, string orderId, CancellationToken cancellationToken);

    /// <summary>Sve narudžbe korisnika, od najnovije.</summary>
    Task<OrderView[]> ListOrdersAsync(string userId, CancellationToken cancellationToken);
}

/// <summary>Rezultat <c>SeedAccountAsync</c> (IOrderService) i <c>SeedAsync</c> (IDroneService).</summary>
[DataContract]
public sealed record SeedResult
{
    [DataMember] public SeedOutcome Outcome { get; init; }
}

[DataContract]
public sealed record CreateOrderRequest
{
    [DataMember] public required string OrderId { get; init; }

    [DataMember] public required string UserId { get; init; }

    [DataMember] public int DestX { get; init; }

    [DataMember] public int DestY { get; init; }

    [DataMember] public long PriceCents { get; init; }

    /// <summary>Testni otkaz koraka 1: narudžba se upisuje kao odbijena sa TestFailure (tech.md 9).</summary>
    [DataMember] public bool ForceReject { get; init; }
}

[DataContract]
public sealed record CreateAndHoldResult
{
    [DataMember] public CreateAndHoldOutcome Outcome { get; init; }
}

[DataContract]
public sealed record SetStatusResult
{
    [DataMember] public SetStatusOutcome Outcome { get; init; }
}

[DataContract]
public sealed record ChargeResult
{
    [DataMember] public ChargeOutcome Outcome { get; init; }
}

[DataContract]
public sealed record RefundChargeResult
{
    [DataMember] public RefundChargeOutcome Outcome { get; init; }
}

[DataContract]
public sealed record StormRefundResult
{
    [DataMember] public StormRefundOutcome Outcome { get; init; }
}

/// <summary>Zahtjev za <c>FinishUnflownAsync</c>. Odredište i cijena služe kada narudžba još ne postoji (db.md 4).</summary>
[DataContract]
public sealed record FinishRequest
{
    [DataMember] public required string UserId { get; init; }

    [DataMember] public required string OrderId { get; init; }

    [DataMember] public int DestX { get; init; }

    [DataMember] public int DestY { get; init; }

    [DataMember] public long PriceCents { get; init; }

    /// <summary>Traženo konačno stanje.</summary>
    [DataMember] public OrderStatus Status { get; init; }

    [DataMember] public StopReason Reason { get; init; }

    /// <summary>Samo uz Reason = TestFailure.</summary>
    [DataMember] public int? FailedStep { get; init; }
}

[DataContract]
public sealed record FinishUnflownResult
{
    [DataMember] public FinishUnflownOutcome Outcome { get; init; }
}

/// <summary>
/// Prikaz narudžbe za čitanje (tech.md 3 i 4). Client ga vraća kao JSON; tekst stanja i razloga
/// dolazi iz <c>Domain.Reasons</c>. Ne sadrži stanje računa.
/// </summary>
[DataContract]
public sealed record OrderView
{
    [DataMember] public required string OrderId { get; init; }

    [DataMember] public int X { get; init; }

    [DataMember] public int Y { get; init; }

    [DataMember] public long PriceCents { get; init; }

    [DataMember] public OrderStatus Status { get; init; }

    [DataMember] public required string StatusText { get; init; }

    [DataMember] public StopReason? Reason { get; init; }

    [DataMember] public string? ReasonText { get; init; }

    /// <summary>s0; poznat kada rezervacija uspije.</summary>
    [DataMember] public long? DepartureSlot { get; init; }

    /// <summary>Početak slota s0 + d, u UTC-u.</summary>
    [DataMember] public DateTime? ExpectedDeliveryAt { get; init; }

    [DataMember] public DateTime CreatedAt { get; init; }
}

/// <summary>Snimak jedne particije OrderService-a (db.md 11).</summary>
[DataContract]
public sealed record OrderServiceSnapshot
{
    [DataMember] public required Account[] Accounts { get; init; }

    [DataMember] public required Order[] Orders { get; init; }

    [DataMember] public required LedgerEntry[] Ledger { get; init; }
}
