using System.Runtime.Serialization;

namespace Domain;

// Zapisi DeliveryOrchestrator-a (db.md 7).

/// <summary>Stanje sage; određuje šta se dalje izvršava (db.md 7 i 8).</summary>
public enum SagaState
{
    Creating,
    Assigning,
    Reserving,
    Charging,
    WaitingTakeoff,
    TakingOff,
    InFlight,
    StormReturning,
    Compensating,
    Done,
}

/// <summary>Stanje para (sektor, slot) u sagi.</summary>
public enum PairState
{
    /// <summary>Prije poziva Reserve.</summary>
    Pending,

    /// <summary>Poslije uspješnog Reserve.</summary>
    Reserved,

    Released,
}

/// <summary>Dokle je stigla kompenzacija, redom izvršavanja (tech.md 5.3).</summary>
public enum CompensationStep
{
    Refund,
    ReleaseSlots,
    ReleaseDrone,
    FinishOrder,
}

/// <summary>Vrsta signala u <c>signals</c>.</summary>
public enum SignalType
{
    Cancel,
    Storm,
    Flight,
}

/// <summary>Par rute u pokušaju rezervacije: (sektor k, s0 + k − 1).</summary>
[DataContract]
public sealed record ReservedPair
{
    [DataMember] public required string SectorId { get; init; }

    [DataMember] public long Slot { get; init; }

    [DataMember] public PairState State { get; init; }
}

/// <summary>Neuspjeli pokušaj rezervacije: par na kojem nije uspio, uzrok i closureId (tech.md 5.2).</summary>
[DataContract]
public sealed record FailedAttempt
{
    [DataMember] public int Attempt { get; init; }

    [DataMember] public required string SectorId { get; init; }

    [DataMember] public long Slot { get; init; }

    /// <summary>Uzrok: Taken, Closed, SlotStarted ili AlreadyReleased.</summary>
    [DataMember] public ReserveOutcome Cause { get; init; }

    /// <summary>Samo uz Cause = Closed.</summary>
    [DataMember] public string? ClosureId { get; init; }
}

/// <summary><c>sagas</c>: orderId → Saga. Red mijenja samo petlja sage, osim pri kreiranju.</summary>
[DataContract]
public sealed record Saga
{
    [DataMember] public required string OrderId { get; init; }

    [DataMember] public required string UserId { get; init; }

    /// <summary>Služi i za prepoznavanje istog ključa sa drugim odredištem.</summary>
    [DataMember] public int DestX { get; init; }

    [DataMember] public int DestY { get; init; }

    /// <summary>sectorId redom; izračunata jednom, na početku.</summary>
    [DataMember] public required string[] Route { get; init; }

    [DataMember] public long PriceCents { get; init; }

    [DataMember] public SagaState State { get; init; }

    [DataMember] public string? DroneId { get; init; }

    /// <summary>Tekući pokušaj rezervacije.</summary>
    [DataMember] public int Attempt { get; init; }

    /// <summary>s0 tekućeg pokušaja.</summary>
    [DataMember] public long? DepartureSlot { get; init; }

    /// <summary>Parovi tekućeg pokušaja.</summary>
    [DataMember] public required ReservedPair[] Pairs { get; init; }

    /// <summary>Da li kompenzacija mora da vrati novac; true tek kada Charge vrati Charged.</summary>
    [DataMember] public bool Charged { get; init; }

    /// <summary>Postoji samo u stanju Compensating.</summary>
    [DataMember] public CompensationStep? CompensationStep { get; init; }

    [DataMember] public required FailedAttempt[] FailedAttempts { get; init; }

    /// <summary>Konačno stanje; upisuje se pri prelazu u Compensating, StormReturning ili Done.</summary>
    [DataMember] public OrderStatus? StopStatus { get; init; }

    /// <summary>Razlog; upisuje se zajedno sa StopStatus.</summary>
    [DataMember] public StopReason? StopReason { get; init; }

    /// <summary>Oluja koja je pogodila narudžbu.</summary>
    [DataMember] public string? StormClosureId { get; init; }

    /// <summary>Broj sektora koje je dron prošao prije prekida; upisuje se u StormReturning.</summary>
    [DataMember] public int? AbortK { get; init; }

    /// <summary>Namjerni otkaz koraka 1–4; samo u testnom režimu.</summary>
    [DataMember] public int? FailStep { get; init; }

    /// <summary>Pauza prije svakog para osim prvog; samo u testnom režimu.</summary>
    [DataMember] public int? ReserveDelayMs { get; init; }

    /// <summary>Pomjeranje s0 prvog pokušaja; samo u testnom režimu.</summary>
    [DataMember] public int? DepartureDelaySlots { get; init; }

    [DataMember] public DateTime CreatedAt { get; init; }

    [DataMember] public DateTime UpdatedAt { get; init; }

    /// <summary>Trenutak odbijanja ili uspješne naplate; osnova za p95.</summary>
    [DataMember] public DateTime? DecidedAt { get; init; }
}

/// <summary>
/// <c>signals</c>: ključ iz db.md 3 → Signal. Postavljeno je samo polje koje odgovara vrsti:
/// IdempotencyKey za Cancel, Storm za Storm i Flight za Flight.
/// </summary>
[DataContract]
public sealed record Signal
{
    [DataMember] public SignalType Type { get; init; }

    /// <summary>Trenutak upisa signala.</summary>
    [DataMember] public DateTime At { get; init; }

    /// <summary>Idempotency-Key potvrde otkazivanja; samo za Cancel.</summary>
    [DataMember] public string? IdempotencyKey { get; init; }

    /// <summary>Samo za Storm.</summary>
    [DataMember] public StormNotice? Storm { get; init; }

    /// <summary>Samo za Flight.</summary>
    [DataMember] public DroneEvent? Flight { get; init; }
}
