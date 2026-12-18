namespace Domain;

/// <summary>
/// Snimak podataka nad kojim radi checker (db.md 11): svi redovi iz <c>accounts</c>, <c>orders</c>,
/// <c>ledger</c>, <c>drones</c>, <c>assignments</c>, <c>flights</c>, <c>slots</c>, <c>releases</c>,
/// <c>closures</c> i <c>sagas</c>, broj aktivnih saga i tekući slot u trenutku snimanja.
/// Outbox kolekcije i <c>signals</c> nisu u snimku.
/// </summary>
/// <remarks>
/// Snimak se ne šalje preko remoting-a i ne upisuje u Reliable Collections: Client ga spaja iz
/// snimaka particija (<c>SnapshotCollector</c>), pa nema <c>[DataContract]</c>.
/// </remarks>
public sealed record SystemSnapshot
{
    public required Account[] Accounts { get; init; }

    public required Order[] Orders { get; init; }

    public required LedgerEntry[] Ledger { get; init; }

    public required Drone[] Drones { get; init; }

    public required Assignment[] Assignments { get; init; }

    public required Flight[] Flights { get; init; }

    public required SlotCell[] Slots { get; init; }

    /// <summary>Redovi iz <c>releases</c>, sa ključem (db.md 6).</summary>
    public required ReleaseEntry[] Releases { get; init; }

    public required Closure[] Closures { get; init; }

    public required Saga[] Sagas { get; init; }

    /// <summary>Broj redova u <c>activeSagas</c>; rezultat je konačan samo kada je 0 (tech.md 10).</summary>
    public int ActiveSagaCount { get; init; }

    /// <summary>Tekući slot u trenutku snimanja.</summary>
    public long CurrentSlot { get; init; }
}
