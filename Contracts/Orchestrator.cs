using System.Runtime.Serialization;
using Domain;
using Microsoft.ServiceFabric.Services.Remoting;

namespace Contracts;

// DeliveryOrchestrator (tech.md 4): particija ForOrder(orderId).

/// <summary>Glavni interfejs orkestratora: pokretanje sage, otkazivanje i obavještenja iz outbox-a.</summary>
public interface IDeliveryOrchestrator : IService
{
    /// <summary>Trajno zapisuje sagu; ponovljen poziv sa istim argumentima vraća Existing.</summary>
    Task<StartResult> StartAsync(StartRequest request, CancellationToken cancellationToken);

    /// <summary>Upisuje signal otkazivanja; ishodi po redoslijedu provjere iz db.md 7.</summary>
    Task<RequestCancelResult> RequestCancelAsync(string orderId, string userId, string idempotencyKey, CancellationToken cancellationToken);

    /// <summary>Obavještenje iz <c>stormOutbox</c>; za sagu koja nije Done upisuje signal.</summary>
    Task<NotifyResult> NotifyStormAsync(StormNotice notice, CancellationToken cancellationToken);

    /// <summary>Događaj leta iz <c>droneOutbox</c>; za sagu koja nije Done upisuje signal.</summary>
    Task<NotifyResult> NotifyFlightAsync(DroneEvent droneEvent, CancellationToken cancellationToken);

    /// <summary>Saga bez provjere vlasnika, samo za admin rute; null ako ne postoji.</summary>
    Task<SagaView?> GetSagaForAdminAsync(string orderId, CancellationToken cancellationToken);

    /// <summary>Sve sage ove particije i broj aktivnih, za checker (db.md 11).</summary>
    Task<OrchestratorSnapshot> GetSnapshotAsync(CancellationToken cancellationToken);
}

/// <summary>Čitanje sage za vlasnika; ništa ne mijenja. Jedini interfejs orkestratora za koji AssistantService pravi proksi.</summary>
public interface ISagaQueries : IService
{
    /// <summary>Saga korisnika, ili null za tuđu i nepostojeću.</summary>
    Task<SagaView?> GetSagaAsync(string orderId, string userId, CancellationToken cancellationToken);
}

/// <summary>Zahtjev za novu sagu. Testna polja se zanemaruju kada TestMode nije uključen (tech.md 9).</summary>
[DataContract]
public sealed record StartRequest
{
    /// <summary>Najveća vrijednost <c>X-Reserve-Delay-Ms</c> (tech.md 9).</summary>
    public const int MaxReserveDelayMs = 10_000;

    /// <summary>Najveća vrijednost <c>X-Departure-Delay-Slots</c> (tech.md 9).</summary>
    public const int MaxDepartureDelaySlots = 10;

    [DataMember] public required string OrderId { get; init; }

    [DataMember] public required string UserId { get; init; }

    [DataMember] public int DestX { get; init; }

    [DataMember] public int DestY { get; init; }

    /// <summary><c>X-Fail-Step</c>, od 1 do 4.</summary>
    [DataMember] public int? FailStep { get; init; }

    /// <summary><c>X-Reserve-Delay-Ms</c>, od 0 do 10000.</summary>
    [DataMember] public int? ReserveDelayMs { get; init; }

    /// <summary><c>X-Departure-Delay-Slots</c>, od 0 do 10.</summary>
    [DataMember] public int? DepartureDelaySlots { get; init; }
}

[DataContract]
public sealed record StartResult
{
    [DataMember] public StartOutcome Outcome { get; init; }
}

[DataContract]
public sealed record RequestCancelResult
{
    [DataMember] public RequestCancelOutcome Outcome { get; init; }
}

/// <summary>Rezultat <c>NotifyStormAsync</c> i <c>NotifyFlightAsync</c>; poruka se briše iz outbox-a za oba ishoda.</summary>
[DataContract]
public sealed record NotifyResult
{
    [DataMember] public NotifyOutcome Outcome { get; init; }
}

/// <summary>Prikaz sage za čitanje (tech.md 4). Ne sadrži stanje računa.</summary>
[DataContract]
public sealed record SagaView
{
    [DataMember] public required string OrderId { get; init; }

    [DataMember] public int DestX { get; init; }

    [DataMember] public int DestY { get; init; }

    [DataMember] public SagaState State { get; init; }

    /// <summary>Tekući pokušaj rezervacije.</summary>
    [DataMember] public int Attempt { get; init; }

    /// <summary>s0 tekućeg pokušaja.</summary>
    [DataMember] public long? DepartureSlot { get; init; }

    /// <summary>Parovi tekućeg pokušaja, sa stanjem.</summary>
    [DataMember] public required ReservedPair[] Pairs { get; init; }

    [DataMember] public required FailedAttempt[] FailedAttempts { get; init; }

    [DataMember] public OrderStatus? StopStatus { get; init; }

    [DataMember] public StopReason? StopReason { get; init; }

    [DataMember] public string? StormClosureId { get; init; }

    /// <summary>Da li postoji signal otkazivanja.</summary>
    [DataMember] public bool CancelRequested { get; init; }

    /// <summary>Kada je saga zapisana; Client ga prikazuje dok narudžba ne postoji u OrderService-u (tech.md 3).</summary>
    [DataMember] public DateTime CreatedAt { get; init; }
}

/// <summary>
/// Snimak jedne particije orkestratora: sve sage, broj aktivnih, ključevi iz <c>activeSagas</c> i redovi
/// iz <c>signals</c> (db.md 11). Ključevi aktivnih saga i signali se ne prenose u <c>SystemSnapshot</c>;
/// tu su samo da ih integracioni testovi mogu provjeriti.
/// </summary>
[DataContract]
public sealed record OrchestratorSnapshot
{
    [DataMember] public required Saga[] Sagas { get; init; }

    /// <summary>Broj redova u <c>activeSagas</c>.</summary>
    [DataMember] public int ActiveSagaCount { get; init; }

    /// <summary>orderId svih redova u <c>activeSagas</c>.</summary>
    [DataMember] public required string[] ActiveSagaIds { get; init; }

    [DataMember] public required SignalEntry[] Signals { get; init; }
}

/// <summary>
/// Red iz <c>signals</c> u snimku: ključ iz <c>Keys</c> i nepromijenjen Signal. Signal sam ne sadrži
/// narudžbu, kao ni ReleaseMark (db.md 6).
/// </summary>
[DataContract]
public sealed record SignalEntry
{
    [DataMember] public required string Key { get; init; }

    [DataMember] public required Signal Signal { get; init; }
}
