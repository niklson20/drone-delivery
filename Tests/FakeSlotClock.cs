using Domain;

namespace Tests;

/// <summary>
/// Lažni sat za testove (tech.md 2.1): tekući trenutak se zadaje tačno, a slotovi i prozor
/// za polijetanje računaju se istim kodom kao u <see cref="SystemSlotClock"/>.
/// </summary>
public sealed class FakeSlotClock : ISlotClock
{
    private readonly SystemSlotClock _math;
    private DateTime _utcNow;

    public FakeSlotClock(int slotSeconds, DateTime utcNow, int takeoffWindowPercent = 25)
    {
        _math = new SystemSlotClock(slotSeconds, takeoffWindowPercent);
        UtcNow = utcNow;
    }

    /// <summary>Tekući trenutak. Vrijeme koje nije u UTC-u baca izuzetak.</summary>
    public DateTime UtcNow
    {
        get => _utcNow;
        set
        {
            if (value.Kind != DateTimeKind.Utc)
                throw new ArgumentException($"Vrijeme mora biti u UTC-u, a DateTimeKind je {value.Kind}.", nameof(value));
            _utcNow = value;
        }
    }

    public long CurrentSlot => SlotOf(UtcNow);

    public long SlotOf(DateTime utc) => _math.SlotOf(utc);

    public DateTime SlotStart(long slot) => _math.SlotStart(slot);

    public bool IsInTakeoffWindow(long slot, DateTime utc) => _math.IsInTakeoffWindow(slot, utc);

    /// <summary>Pomjera sat unaprijed (ili unazad, za negativan pomak).</summary>
    public void Advance(TimeSpan by) => UtcNow += by;
}
