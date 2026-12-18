using Domain;
using Xunit;

namespace Tests;

/// <summary>Slot i sat, za T = 60 s i T = 5 s (zadatak 2.2, tech.md 6.1).</summary>
[Trait("Zadatak", "2.2")]
public sealed class SlotClockTests
{
    private const long Slot = 29957041;
    private static readonly TimeSpan OneMs = TimeSpan.FromMilliseconds(1);

    /// <summary>T u sekundama i očekivani prozor za polijetanje u milisekundama (25 %).</summary>
    public static TheoryData<int, int> Durations() => new()
    {
        { 60, 15_000 },
        { 5, 1_250 },
    };

    /// <summary>T u sekundama i vrsta vremena koja nije UTC.</summary>
    public static TheoryData<int, DateTimeKind> NonUtcKinds() => new()
    {
        { 60, DateTimeKind.Local },
        { 60, DateTimeKind.Unspecified },
        { 5, DateTimeKind.Local },
        { 5, DateTimeKind.Unspecified },
    };

    [Theory]
    [MemberData(nameof(Durations))]
    public void SlotStartIsAtWholeMultipleOfT(int slotSeconds, int _)
    {
        var clock = new SystemSlotClock(slotSeconds, 25);

        var start = clock.SlotStart(Slot);

        Assert.Equal(DateTimeKind.Utc, start.Kind);
        Assert.Equal(DateTime.UnixEpoch.AddSeconds(Slot * slotSeconds), start);
        Assert.Equal(TimeSpan.FromSeconds(slotSeconds), clock.SlotStart(Slot + 1) - start);
    }

    [Theory]
    [MemberData(nameof(Durations))]
    public void InstantAtSlotStartBelongsToThatSlotAndOneMsEarlierToPrevious(int slotSeconds, int _)
    {
        var clock = new SystemSlotClock(slotSeconds, 25);
        var start = clock.SlotStart(Slot);

        Assert.Equal(Slot, clock.SlotOf(start));
        Assert.Equal(Slot - 1, clock.SlotOf(start - OneMs));
        Assert.Equal(Slot, clock.SlotOf(clock.SlotStart(Slot + 1) - OneMs));
    }

    [Theory]
    [MemberData(nameof(Durations))]
    public void FakeClockCurrentSlotFollowsGivenInstant(int slotSeconds, int _)
    {
        var start = new SystemSlotClock(slotSeconds, 25).SlotStart(Slot);
        var clock = new FakeSlotClock(slotSeconds, start - OneMs);

        Assert.Equal(Slot - 1, clock.CurrentSlot);

        clock.Advance(OneMs);

        Assert.Equal(start, clock.UtcNow);
        Assert.Equal(Slot, clock.CurrentSlot);
    }

    [Theory]
    [MemberData(nameof(Durations))]
    public void TakeoffWindowIncludesStartAndLastMsButNotItsEnd(int slotSeconds, int windowMs)
    {
        var clock = new SystemSlotClock(slotSeconds, 25);
        var start = clock.SlotStart(Slot);
        var end = start + TimeSpan.FromMilliseconds(windowMs);

        Assert.True(clock.IsInTakeoffWindow(Slot, start));
        Assert.True(clock.IsInTakeoffWindow(Slot, end - OneMs));
        Assert.False(clock.IsInTakeoffWindow(Slot, end));
        Assert.False(clock.IsInTakeoffWindow(Slot, start - OneMs));
        Assert.False(clock.IsInTakeoffWindow(Slot - 1, start));
    }

    [Theory]
    [MemberData(nameof(NonUtcKinds))]
    public void NonUtcTimeThrows(int slotSeconds, DateTimeKind kind)
    {
        var clock = new SystemSlotClock(slotSeconds, 25);
        var time = DateTime.SpecifyKind(clock.SlotStart(Slot), kind);

        Assert.Throws<ArgumentException>(() => clock.SlotOf(time));
        Assert.Throws<ArgumentException>(() => clock.IsInTakeoffWindow(Slot, time));
        Assert.Throws<ArgumentException>(() => new FakeSlotClock(slotSeconds, time));
    }

    [Fact]
    public void SystemClockReadsUtc()
    {
        var clock = new SystemSlotClock(60, 25);

        Assert.Equal(DateTimeKind.Utc, clock.UtcNow.Kind);
        Assert.InRange(clock.CurrentSlot, clock.SlotOf(DateTime.UtcNow) - 1, clock.SlotOf(DateTime.UtcNow) + 1);
    }

    [Theory]
    [InlineData(0, 25)]
    [InlineData(-5, 25)]
    [InlineData(60, 0)]
    [InlineData(60, 101)]
    public void InvalidSettingsThrow(int slotSeconds, int takeoffWindowPercent)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SystemSlotClock(slotSeconds, takeoffWindowPercent));
    }
}
