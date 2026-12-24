using System.Runtime.Serialization;
using Domain;
using Microsoft.ServiceFabric.Services.Remoting;

namespace Contracts;

// AirspaceService (tech.md 4, db.md 6): particija ForSector(sectorId).

/// <summary>Glavni interfejs AirspaceService-a: rezervacije, ulazak u sektor i zatvaranja.</summary>
public interface IAirspaceService : IService
{
    /// <summary>Korak 3, jedan par (sektor, slot).</summary>
    Task<ReserveResult> ReserveAsync(ReserveRequest request, CancellationToken cancellationToken);

    /// <summary>Oslobađa par iz pokušaja i uvijek ostavlja trag u <c>releases</c>.</summary>
    Task<SlotReleaseResult> ReleaseAsync(string orderId, int attempt, string sectorId, long slot, CancellationToken cancellationToken);

    /// <summary>Provjera pri ulasku u sektor; ništa ne mijenja.</summary>
    Task<ConfirmEntryResult> ConfirmEntryAsync(string orderId, string sectorId, long slot, CancellationToken cancellationToken);

    /// <summary>Zatvaranje sektora od sljedećeg slota, sa obavještenjima u <c>stormOutbox</c>.</summary>
    Task<CloseSectorResult> CloseSectorAsync(CloseSectorRequest request, CancellationToken cancellationToken);

    /// <summary>Pauza slanja iz <c>stormOutbox</c>; samo u testnom režimu.</summary>
    Task<SetStormOutboxPausedResult> SetStormOutboxPausedAsync(bool paused, CancellationToken cancellationToken);

    /// <summary>Svi slotovi, tragovi oslobađanja, zatvaranja i neposlata obavještenja ove particije (db.md 11).</summary>
    Task<AirspaceServiceSnapshot> GetSnapshotAsync(CancellationToken cancellationToken);
}

/// <summary>Čitanje zatvaranja; ništa ne mijenja.</summary>
public interface IAirspaceQueries : IService
{
    /// <summary>Zatvaranja sektora, od najnovijeg.</summary>
    Task<Closure[]> GetClosuresAsync(string sectorId, CancellationToken cancellationToken);
}

[DataContract]
public sealed record ReserveRequest
{
    [DataMember] public required string OrderId { get; init; }

    [DataMember] public required string DroneId { get; init; }

    /// <summary>Pokušaj rezervacije, od 1 do 3.</summary>
    [DataMember] public int Attempt { get; init; }

    [DataMember] public required string SectorId { get; init; }

    [DataMember] public long Slot { get; init; }
}

/// <summary>Rezultat <c>ReserveAsync</c>; ClosureId postoji samo uz Closed.</summary>
[DataContract]
public sealed record ReserveResult
{
    [DataMember] public ReserveOutcome Outcome { get; init; }

    [DataMember] public string? ClosureId { get; init; }
}

[DataContract]
public sealed record SlotReleaseResult
{
    [DataMember] public SlotReleaseOutcome Outcome { get; init; }
}

/// <summary>Rezultat <c>ConfirmEntryAsync</c>; ClosureId postoji samo uz Closed.</summary>
[DataContract]
public sealed record ConfirmEntryResult
{
    [DataMember] public ConfirmEntryOutcome Outcome { get; init; }

    [DataMember] public string? ClosureId { get; init; }
}

[DataContract]
public sealed record CloseSectorRequest
{
    /// <summary>Najveći broj slotova jednog zatvaranja (db.md 6).</summary>
    public const int MaxSlots = 100;

    [DataMember] public required string ClosureId { get; init; }

    [DataMember] public required string SectorId { get; init; }

    /// <summary>
    /// Broj slotova, od 1 do 100; null znači podrazumijevano trajanje, <c>DefaultClosureSlots</c> AirspaceService-a.
    /// </summary>
    [DataMember] public int? Slots { get; init; }
}

/// <summary>Rezultat <c>CloseSectorAsync</c>; za Closed i Existing sa upisanim intervalom.</summary>
[DataContract]
public sealed record CloseSectorResult
{
    [DataMember] public CloseSectorOutcome Outcome { get; init; }

    /// <summary>Prvi zatvoreni slot, uključen.</summary>
    [DataMember] public long FromSlot { get; init; }

    /// <summary>Posljednji zatvoreni slot, uključen.</summary>
    [DataMember] public long ToSlot { get; init; }

    /// <summary>Broj pogođenih narudžbi, odnosno upisanih obavještenja u <c>stormOutbox</c>.</summary>
    [DataMember] public int AffectedOrders { get; init; }
}

[DataContract]
public sealed record SetStormOutboxPausedResult
{
    [DataMember] public SetStormOutboxPausedOutcome Outcome { get; init; }
}

/// <summary>Snimak jedne particije AirspaceService-a (db.md 11).</summary>
[DataContract]
public sealed record AirspaceServiceSnapshot
{
    [DataMember] public required SlotCell[] Slots { get; init; }

    [DataMember] public required ReleaseEntry[] Releases { get; init; }

    [DataMember] public required Closure[] Closures { get; init; }

    /// <summary>Redovi iz <c>stormOutbox</c>; služe provjerama i ne ulaze u <c>SystemSnapshot</c>.</summary>
    [DataMember] public required StormNotice[] StormOutbox { get; init; }
}
