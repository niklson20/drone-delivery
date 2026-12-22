using Domain;
using Xunit;

namespace Tests;

/// <summary>
/// Odluka o intervalu zatvaranja na granici slota, sa lažnim satom (zadatak 6.5, tech.md 7).
/// </summary>
[Trait("Zadatak", "6.5")]
public sealed class ClosureWindowTests
{
    /// <summary>Prvi slot zatvaranja; sat je na početku testa u slotu F − 1.</summary>
    private const long F = 29957041;

    private static readonly TimeSpan OneMs = TimeSpan.FromMilliseconds(1);

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(100)]
    public void IntervalStartsAtNextSlotWhenItHasNotStarted(int slots)
    {
        var clock = ClockBeforeF(TimeSpan.FromSeconds(2));
        var before = clock.CurrentSlot;
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(new ClosureWindow(F, F + slots - 1), ClosureWindow.Plan(before, clock.CurrentSlot, slots));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(100)]
    public void SlotStartedBetweenReadsAsksForRetryAndNewClosureStartsOneSlotLater(int slots)
    {
        var clock = ClockBeforeF(OneMs);
        var before = clock.CurrentSlot;
        clock.Advance(OneMs);

        Assert.Null(ClosureWindow.Plan(before, clock.CurrentSlot, slots));

        // Ponovljena transakcija ponovo čita sat i prije i poslije zaključavanja.
        var retryBefore = clock.CurrentSlot;
        clock.Advance(OneMs);
        Assert.Equal(new ClosureWindow(F + 1, F + slots), ClosureWindow.Plan(retryBefore, clock.CurrentSlot, slots));
    }

    [Fact]
    public void LastMillisecondBeforeSlotStillClosesIt()
    {
        var clock = ClockBeforeF(2 * OneMs);
        var before = clock.CurrentSlot;
        clock.Advance(OneMs);

        Assert.Equal(new ClosureWindow(F, F), ClosureWindow.Plan(before, clock.CurrentSlot, slots: 1));
    }

    [Fact]
    public void LockingLongerThanWholeSlotAsksForRetry()
    {
        var clock = ClockBeforeF(OneMs);
        var before = clock.CurrentSlot;
        clock.Advance(TimeSpan.FromSeconds(12));

        Assert.Null(ClosureWindow.Plan(before, clock.CurrentSlot, slots: 3));
    }

    [Fact]
    public void WindowToLockIsTheOneThatPlanConfirms()
    {
        Assert.Equal(ClosureWindow.Plan(F - 1, F - 1, 7), ClosureWindow.After(F - 1, 7));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveSlotCountIsRejected(int slots)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ClosureWindow.Plan(F - 1, F - 1, slots));
    }

    private static FakeSlotClock ClockBeforeF(TimeSpan by)
    {
        var clock = new FakeSlotClock(slotSeconds: 5, DateTime.UnixEpoch);
        clock.UtcNow = clock.SlotStart(F) - by;
        return clock;
    }
}
