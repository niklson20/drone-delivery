namespace Domain;

/// <summary>Pravilo checker-a (db.md 11, „Tačna pravila"), redom kojim se provjeravaju.</summary>
public enum ViolationRule
{
    /// <summary>Invarijanta 1: najviše jedan dron po paru (sektor, slot).</summary>
    SlotConflict,

    /// <summary>Invarijanta 2: dron je u tačno jednom stanju i ima najviše jednu aktivnu narudžbu.</summary>
    DroneState,

    /// <summary>Invarijanta 3: nema dvostruke naplate, a iznosi odgovaraju stanju narudžbe.</summary>
    Money,

    /// <summary>Invarijanta 4: nijedan let ne prolazi kroz zatvoren sektor.</summary>
    ClosedSector,

    /// <summary>Rezervacija koju drži završena saga ili raniji neuspjeli pokušaj.</summary>
    DanglingSlot,

    /// <summary>Dron ili dodjela koja je ostala aktivna za završenu sagu.</summary>
    DroneOfFinishedSaga,
}

/// <summary>Jedno kršenje: pravilo, narudžba, dron ili slotKey, i sporne vrijednosti (db.md 11).</summary>
public sealed record Violation
{
    public ViolationRule Rule { get; init; }

    /// <summary>orderId, droneId ili slotKey na koji se kršenje odnosi; za stanje računa userId (pravilo Money).</summary>
    public required string Subject { get; init; }

    /// <summary>Sporne vrijednosti, kao tekst za ispis.</summary>
    public required string Details { get; init; }
}
