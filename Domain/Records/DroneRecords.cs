using System.Runtime.Serialization;

namespace Domain;

// Zapisi DroneService-a (db.md 5).

public enum DroneStatus
{
    Free,
    Assigned,
    InFlight,
    Returning,
}

public enum AssignmentState
{
    Active,
    Released,
    Flown,
}

public enum FlightState
{
    InFlight,
    Delivered,
    Aborted,
}

/// <summary>Događaj leta za orkestrator, iz <c>droneOutbox</c> (db.md 5 i 9).</summary>
public enum DroneEventType
{
    Delivered,
    Aborted,
}

/// <summary><c>drones</c>: droneId → Drone.</summary>
[DataContract]
public sealed record Drone
{
    [DataMember] public required string DroneId { get; init; }

    [DataMember] public DroneStatus Status { get; init; }

    /// <summary>Aktivna narudžba; postoji samo za Assigned i InFlight.</summary>
    [DataMember] public string? OrderId { get; init; }

    /// <summary>Početak slota u kojem dron postaje slobodan; samo za Returning.</summary>
    [DataMember] public long? FreeAtSlot { get; init; }
}

/// <summary>
/// <c>assignments</c>: orderId → Assignment. Ne briše se poslije oslobađanja; Release bez dodjele
/// upisuje Released bez drona, kao trag.
/// </summary>
[DataContract]
public sealed record Assignment
{
    [DataMember] public required string OrderId { get; init; }

    /// <summary>null samo za trag koji je Release upisao kada dodjela nije postojala.</summary>
    [DataMember] public string? DroneId { get; init; }

    [DataMember] public AssignmentState State { get; init; }
}

/// <summary>Sektor u koji je dron ušao i slot u kojem je ušao.</summary>
[DataContract]
public sealed record SectorPass
{
    [DataMember] public required string SectorId { get; init; }

    [DataMember] public long Slot { get; init; }
}

/// <summary><c>flights</c>: orderId → Flight. Pravi se pri polijetanju i ostaje kao istorija.</summary>
[DataContract]
public sealed record Flight
{
    [DataMember] public required string OrderId { get; init; }

    [DataMember] public required string DroneId { get; init; }

    /// <summary>sectorId redom, od 1 do 4.</summary>
    [DataMember] public required string[] Route { get; init; }

    /// <summary>s0.</summary>
    [DataMember] public long DepartureSlot { get; init; }

    /// <summary>Svaki sektor u koji je dron ušao, redom; dokaz za invarijante 1 i 4.</summary>
    [DataMember] public required SectorPass[] Visited { get; init; }

    [DataMember] public FlightState State { get; init; }

    /// <summary>Oluja koja je prekinula let.</summary>
    [DataMember] public string? AbortClosureId { get; init; }
}

/// <summary>
/// <c>droneOutbox</c>: <c>{orderId}|{događaj}</c> → DroneEvent. Isti zapis orkestrator upisuje
/// u <c>signals</c> (db.md 7).
/// </summary>
[DataContract]
public sealed record DroneEvent
{
    [DataMember] public required string OrderId { get; init; }

    [DataMember] public DroneEventType Type { get; init; }

    /// <summary>k, broj sektora koje je dron prošao prije prekida; samo za Aborted.</summary>
    [DataMember] public int? AbortK { get; init; }

    /// <summary>Oluja koja je prekinula let; samo za Aborted.</summary>
    [DataMember] public string? ClosureId { get; init; }
}
