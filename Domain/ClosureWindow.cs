namespace Domain;

/// <summary>
/// Interval zatvaranja sektora [FromSlot, ToSlot], oba kraja uključena (tech.md 7, db.md 6).
/// Zatvaranje počinje od slota koji slijedi poslije tekućeg i nikad ne mijenja slot koji je već počeo.
/// </summary>
public readonly record struct ClosureWindow(long FromSlot, long ToSlot)
{
    /// <summary>Interval za zatvaranje u tekućem slotu: F = tekući + 1, ToSlot = F + Slots − 1.</summary>
    public static ClosureWindow After(long currentSlot, int slots)
    {
        if (slots < 1)
            throw new ArgumentOutOfRangeException(nameof(slots), slots, "Mora biti najmanje 1.");

        return new ClosureWindow(currentSlot + 1, currentSlot + slots);
    }

    /// <summary>
    /// Odluka na granici slota, iz dva čitanja sata: prije i poslije zaključavanja redova intervala.
    /// Vraća null ako je F počeo između njih; transakcija se tada ponavlja sa novim intervalom.
    /// </summary>
    public static ClosureWindow? Plan(long slotBeforeLocking, long slotAfterLocking, int slots)
    {
        var window = After(slotBeforeLocking, slots);
        return slotAfterLocking >= window.FromSlot ? null : window;
    }
}
