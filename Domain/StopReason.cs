namespace Domain;

/// <summary>
/// Kod razloga za odbijenu, otkazanu i vraćenu narudžbu (prd.md 5.5). Tekst i konačno stanje
/// koje svaki kod dozvoljava su u <c>Reasons</c>.
/// </summary>
public enum StopReason
{
    /// <summary>Nedovoljno sredstava na računu; korak 1.</summary>
    InsufficientFunds,

    /// <summary>Nema slobodnog drona u bazi; korak 2.</summary>
    NoDrone,

    /// <summary>Nijedan od 3 pokušaja rezervacije nije uspio.</summary>
    NoSlot,

    /// <summary>Testni otkaz koraka k (<c>X-Fail-Step</c>); broj koraka se čuva posebno.</summary>
    TestFailure,

    /// <summary>Korisnik je potvrdio otkazivanje prije polijetanja.</summary>
    UserCancelled,

    /// <summary>Zatvaranje sektora prije ili poslije polijetanja.</summary>
    Storm,

    /// <summary>Slot s0 je počeo, a dron nije poletio u prozoru za polijetanje.</summary>
    MissedDeparture,
}
