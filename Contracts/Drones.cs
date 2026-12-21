using System.Runtime.Serialization;
using Domain;
using Microsoft.ServiceFabric.Services.Remoting;

namespace Contracts;

// DroneService (tech.md 4, db.md 5): imenovana particija zone-{n}.

/// <summary>Glavni interfejs DroneService-a: dronovi, dodjele i letovi jedne zone.</summary>
public interface IDroneService : IService
{
    /// <summary>Upisuje dronove zone ove particije koji još ne postoje, kao Free.</summary>
    Task<SeedResult> SeedAsync(CancellationToken cancellationToken);

    /// <summary>Korak 2: dodjela slobodnog drona.</summary>
    Task<AssignResult> AssignAsync(string orderId, CancellationToken cancellationToken);

    /// <summary>Kompenzacija koraka 2; bez dodjele ostavlja trag Released.</summary>
    Task<DroneReleaseResult> ReleaseAsync(string orderId, CancellationToken cancellationToken);

    /// <summary>Polijetanje (pivot), samo u prozoru za polijetanje slota s0.</summary>
    Task<TakeOffResult> TakeOffAsync(TakeOffRequest request, CancellationToken cancellationToken);

    /// <summary>Prekid leta zbog oluje (tech.md 7).</summary>
    Task<AbortResult> AbortAsync(string orderId, string closureId, CancellationToken cancellationToken);

    /// <summary>Svi dronovi, dodjele i letovi ove particije, za checker (db.md 11).</summary>
    Task<DroneServiceSnapshot> GetSnapshotAsync(CancellationToken cancellationToken);
}

/// <summary>Rezultat <c>AssignAsync</c>; DroneId postoji samo uz Assigned.</summary>
[DataContract]
public sealed record AssignResult
{
    [DataMember] public AssignOutcome Outcome { get; init; }

    [DataMember] public string? DroneId { get; init; }
}

[DataContract]
public sealed record DroneReleaseResult
{
    [DataMember] public DroneReleaseOutcome Outcome { get; init; }
}

[DataContract]
public sealed record TakeOffRequest
{
    [DataMember] public required string OrderId { get; init; }

    /// <summary>sectorId redom, od 1 do 4.</summary>
    [DataMember] public required string[] Route { get; init; }

    /// <summary>s0.</summary>
    [DataMember] public long DepartureSlot { get; init; }
}

[DataContract]
public sealed record TakeOffResult
{
    [DataMember] public TakeOffOutcome Outcome { get; init; }
}

/// <summary>Rezultat <c>AbortAsync</c>; K i FreeAtSlot postoje samo uz Aborted.</summary>
[DataContract]
public sealed record AbortResult
{
    [DataMember] public AbortOutcome Outcome { get; init; }

    /// <summary>Broj sektora koje je dron prošao prije prekida.</summary>
    [DataMember] public int? K { get; init; }

    /// <summary>s0 + 2k.</summary>
    [DataMember] public long? FreeAtSlot { get; init; }
}

/// <summary>Snimak jedne particije DroneService-a (db.md 11).</summary>
[DataContract]
public sealed record DroneServiceSnapshot
{
    [DataMember] public required Drone[] Drones { get; init; }

    [DataMember] public required Assignment[] Assignments { get; init; }

    [DataMember] public required Flight[] Flights { get; init; }

    /// <summary>Redovi iz <c>droneOutbox</c>; služe provjerama i ne ulaze u <c>SystemSnapshot</c> (db.md 11).</summary>
    [DataMember] public required DroneEvent[] DroneOutbox { get; init; }
}
