namespace Domain;

/// <summary>
/// Sat računara (tech.md 6.1). Računa u cijelim milisekundama od Unix epohe, bez razlomaka.
/// Ovo je jedino mjesto u kodu koje čita <see cref="DateTime.UtcNow"/>.
/// </summary>
public sealed class SystemSlotClock : ISlotClock
{
    private readonly long _slotMs;
    private readonly long _takeoffWindowMs;

    /// <param name="slotSeconds">Trajanje slota T, u sekundama (SlotSeconds, tech.md 9).</param>
    /// <param name="takeoffWindowPercent">Dio slota u kojem je polijetanje dozvoljeno, u procentima (TakeoffWindowPercent, tech.md 9).</param>
    public SystemSlotClock(int slotSeconds, int takeoffWindowPercent)
    {
        if (slotSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(slotSeconds), slotSeconds, "Trajanje slota mora biti pozitivno.");
        if (takeoffWindowPercent <= 0 || takeoffWindowPercent > 100)
            throw new ArgumentOutOfRangeException(nameof(takeoffWindowPercent), takeoffWindowPercent, "Prozor za polijetanje mora biti od 1 do 100 %.");

        SlotSeconds = slotSeconds;
        TakeoffWindowPercent = takeoffWindowPercent;
        _slotMs = slotSeconds * 1000L;
        _takeoffWindowMs = _slotMs * takeoffWindowPercent / 100;
    }

    public int SlotSeconds { get; }

    public int TakeoffWindowPercent { get; }

    public DateTime UtcNow => DateTime.UtcNow;

    public long CurrentSlot => SlotOf(UtcNow);

    public long SlotOf(DateTime utc) => FloorDiv(MillisecondsSinceEpoch(utc), _slotMs);

    public DateTime SlotStart(long slot) => DateTime.UnixEpoch.AddTicks(slot * _slotMs * TimeSpan.TicksPerMillisecond);

    public bool IsInTakeoffWindow(long slot, DateTime utc)
    {
        var start = slot * _slotMs;
        var ms = MillisecondsSinceEpoch(utc);
        return ms >= start && ms < start + _takeoffWindowMs;
    }

    /// <summary>Cijele milisekunde od Unix epohe, zaokružene naniže. Vrijeme koje nije u UTC-u baca izuzetak.</summary>
    private static long MillisecondsSinceEpoch(DateTime utc)
    {
        if (utc.Kind != DateTimeKind.Utc)
            throw new ArgumentException($"Vrijeme mora biti u UTC-u, a DateTimeKind je {utc.Kind}.", nameof(utc));

        return FloorDiv((utc - DateTime.UnixEpoch).Ticks, TimeSpan.TicksPerMillisecond);
    }

    private static long FloorDiv(long value, long divisor)
    {
        var quotient = value / divisor;
        return value % divisor < 0 ? quotient - 1 : quotient;
    }
}
