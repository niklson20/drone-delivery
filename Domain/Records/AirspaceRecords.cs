using System.Runtime.Serialization;

namespace Domain;

// Zapisi AirspaceService-a (db.md 6).

/// <summary>
/// <c>slots</c>: slotKey → SlotCell. Rezervacija i zatvaranje su namjerno u istom redu.
/// Slobodan i otvoren par nema red.
/// </summary>
[DataContract]
public sealed record SlotCell
{
    [DataMember] public required string SectorId { get; init; }

    [DataMember] public long Slot { get; init; }

    /// <summary>Ko drži rezervaciju.</summary>
    [DataMember] public string? OrderId { get; init; }

    [DataMember] public string? DroneId { get; init; }

    /// <summary>Pokušaj rezervacije, od 1 do 3.</summary>
    [DataMember] public int? Attempt { get; init; }

    /// <summary>Ako je postavljen, sektor je u tom slotu zatvoren.</summary>
    [DataMember] public string? ClosureId { get; init; }
}

/// <summary><c>releases</c>: <c>{orderId}|{attempt}|{sectorId}</c> → ReleaseMark. Trag da je par u tom pokušaju oslobođen.</summary>
[DataContract]
public sealed record ReleaseMark
{
    [DataMember] public long Slot { get; init; }

    [DataMember] public DateTime ReleasedAt { get; init; }
}

/// <summary>
/// Red iz <c>releases</c> u snimku (db.md 11): ključ iz <c>Keys.ReleaseKey</c> i nepromijenjen trag,
/// jer ReleaseMark sam ne sadrži narudžbu, pokušaj ni sektor.
/// </summary>
[DataContract]
public sealed record ReleaseEntry
{
    /// <summary><c>{orderId}|{attempt}|{sectorId}</c>.</summary>
    [DataMember] public required string Key { get; init; }

    [DataMember] public required ReleaseMark Mark { get; init; }
}

/// <summary><c>closures</c>: closureId → Closure. Oba kraja intervala su uključena.</summary>
[DataContract]
public sealed record Closure
{
    [DataMember] public required string ClosureId { get; init; }

    [DataMember] public required string SectorId { get; init; }

    [DataMember] public long FromSlot { get; init; }

    [DataMember] public long ToSlot { get; init; }

    /// <summary>Broj pogođenih narudžbi pri zatvaranju. Ponovljen CloseSector vraća ovaj broj, jer se obavještenja poslije slanja brišu.</summary>
    [DataMember] public int AffectedOrders { get; init; }

    [DataMember] public DateTime CreatedAt { get; init; }
}

/// <summary>
/// <c>stormOutbox</c>: <c>{closureId}|{orderId}</c> → StormNotice. Jedno obavještenje po pogođenoj
/// narudžbi; isti zapis orkestrator upisuje u <c>signals</c> (db.md 7).
/// </summary>
[DataContract]
public sealed record StormNotice
{
    [DataMember] public required string ClosureId { get; init; }

    [DataMember] public required string OrderId { get; init; }

    [DataMember] public int Attempt { get; init; }

    [DataMember] public required string SectorId { get; init; }

    [DataMember] public long Slot { get; init; }
}
