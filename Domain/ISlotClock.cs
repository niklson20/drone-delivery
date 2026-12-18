namespace Domain;

/// <summary>
/// Jedini izvor vremena u sistemu (tech.md 6.1). Testovi podmeću lažni sat, a produkcijski kod
/// koristi <see cref="SystemSlotClock"/>. Sva vremena su u UTC-u; drugo vrijeme baca izuzetak.
/// </summary>
public interface ISlotClock
{
    /// <summary>Tekući trenutak, u UTC-u.</summary>
    DateTime UtcNow { get; }

    /// <summary>Slot tekućeg trenutka: <c>SlotOf(UtcNow)</c>.</summary>
    long CurrentSlot { get; }

    /// <summary>Slot trenutka: ⌊ms od Unix epohe / (T · 1000)⌋. Trenutak tačno na početku slota pripada tom slotu.</summary>
    long SlotOf(DateTime utc);

    /// <summary>Početak slota: epoha + s · T · 1000 ms, u UTC-u.</summary>
    DateTime SlotStart(long slot);

    /// <summary>
    /// Trenutak je u prozoru za polijetanje slota: [SlotStart(s), SlotStart(s) + T · 1000 · TakeoffWindowPercent / 100 ms).
    /// </summary>
    bool IsInTakeoffWindow(long slot, DateTime utc);
}
