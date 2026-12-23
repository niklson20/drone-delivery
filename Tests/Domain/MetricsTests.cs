using Domain;
using Xunit;

namespace Tests;

/// <summary>Metrike iz saga sa poznatim vremenima (zadatak 7.1, tech.md 10).</summary>
[Trait("Zadatak", "7.1")]
public sealed class MetricsTests
{
    private static readonly DateTime Start = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void P95Of20SagasIsThe19thDurationByNearestRank()
    {
        // Sortirano: 100, 120, 150, ..., 2100 (18.), 3700 (19.), 9000 (20.). ⌈0,95 · 20⌉ = 19, pa je p95 = 3700.
        // Interpolacija bi dala 3965, a najveća vrijednost je 9000.
        int[] durations =
            [900, 150, 9000, 400, 1200, 100, 3700, 700, 250, 2100, 500, 120, 1500, 300, 800, 1800, 200, 600, 1000, 350];
        Assert.Equal(20, durations.Length);
        var sagas = durations.Select((ms, i) => Delivered(Start.AddSeconds(3 * i), ms)).ToArray();

        Assert.Equal(3700, Metrics.Compute(sagas, null, null).P95Ms);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(10, 10)]
    [InlineData(19, 19)]
    [InlineData(21, 20)]
    [InlineData(40, 38)]
    [InlineData(100, 95)]
    public void P95TakesElementAtCeilingOfRank(int count, int expectedRank)
    {
        // Trajanje i-te sage je i ms, pa je p95 jednak rangu. Ulaz je u opadajućem redoslijedu.
        var sagas = Enumerable.Range(1, count).Reverse().Select(ms => Delivered(Start, ms));

        Assert.Equal(expectedRank, Metrics.Compute(sagas, null, null).P95Ms);
    }

    [Fact]
    public void CountsAndThroughputMatchInput()
    {
        Saga[] sagas =
        [
            Delivered(Start, 1000),
            Delivered(Start.AddSeconds(10), 1000),
            Finished(Start.AddSeconds(20), 1000, OrderStatus.Refunded, StopReason.Storm),
            // Otkazana prije naplate nema DecidedAt, a otkazana poslije naplate ima.
            Finished(Start.AddSeconds(30), null, OrderStatus.Cancelled, StopReason.UserCancelled),
            Finished(Start.AddSeconds(40), 1000, OrderStatus.Cancelled, StopReason.MissedDeparture),
            Rejected(Start.AddSeconds(50), StopReason.InsufficientFunds),
            Rejected(Start.AddSeconds(60), StopReason.NoDrone),
            Rejected(Start.AddSeconds(70), StopReason.NoDrone),
            Rejected(Start.AddSeconds(80), StopReason.NoDrone),
            Rejected(Start.AddSeconds(90), StopReason.NoSlot),
            // Najkasniji DecidedAt je Start + 120 s, pa je trajanje tačno 2 minuta.
            Active(Start.AddSeconds(119), 1000, SagaState.InFlight),
            Active(Start.AddSeconds(130), null, SagaState.Reserving),
        ];

        var result = Metrics.Compute(sagas, null, null);

        Assert.Equal(12, result.Total);
        Assert.Equal(10, result.Decided);
        Assert.Equal((2, 2, 1, 2), (result.Delivered, result.Cancelled, result.Refunded, result.Active));
        Assert.Equal(
            new Dictionary<StopReason, int>
            {
                [StopReason.InsufficientFunds] = 1,
                [StopReason.NoDrone] = 3,
                [StopReason.NoSlot] = 1,
            },
            result.RejectedByReason);
        Assert.Equal(5.0, result.ThroughputPerMinute!.Value, precision: 9);
    }

    [Fact]
    public void SagaInCompensationIsActiveAndDecidedButNotYetRejected()
    {
        var saga = Rejected(Start, StopReason.NoDrone) with { State = SagaState.Compensating };

        var result = Metrics.Compute([saga], null, null);

        Assert.Equal((1, 1, 1), (result.Total, result.Active, result.Decided));
        Assert.Empty(result.RejectedByReason);
    }

    [Fact]
    public void SagasOutsideIntervalAreNotCounted()
    {
        var from = Start;
        var to = Start.AddMinutes(1);
        Saga[] sagas =
        [
            // Prije intervala; odluka pada u interval, ali se gleda samo CreatedAt.
            Rejected(from.AddTicks(-1), StopReason.InsufficientFunds, 50_000),
            Rejected(from, StopReason.NoDrone, 200),
            // Posljednji trenutak intervala; odluka je poslije njega.
            Delivered(to.AddTicks(-1), 300),
            Rejected(to, StopReason.NoSlot, 90_000),
            Active(to.AddMinutes(1), null, SagaState.Creating),
        ];

        var result = Metrics.Compute(sagas, from, to);

        Assert.Equal((from, to), (result.From, result.To));
        Assert.Equal((2, 2, 1, 0), (result.Total, result.Decided, result.Delivered, result.Active));
        Assert.Equal(new Dictionary<StopReason, int> { [StopReason.NoDrone] = 1 }, result.RejectedByReason);
        Assert.Equal(300, result.P95Ms);
        var minutes = (to.AddTicks(-1).AddMilliseconds(300) - from).TotalMinutes;
        Assert.Equal(2 / minutes, result.ThroughputPerMinute!.Value, precision: 9);
    }

    [Fact]
    public void MissingBoundIsOpen()
    {
        Saga[] sagas = [Delivered(Start.AddHours(-1), 100), Delivered(Start, 100), Delivered(Start.AddHours(1), 100)];

        Assert.Equal(3, Metrics.Compute(sagas, null, null).Total);
        Assert.Equal(2, Metrics.Compute(sagas, Start, null).Total);
        Assert.Equal(1, Metrics.Compute(sagas, null, Start).Total);
    }

    [Fact]
    public void WithoutDecidedSagasP95AndThroughputAreNull()
    {
        foreach (var sagas in new Saga[][] { [], [Active(Start, null, SagaState.Creating)] })
        {
            var result = Metrics.Compute(sagas, null, null);

            Assert.Equal(0, result.Decided);
            Assert.Null(result.P95Ms);
            Assert.Null(result.ThroughputPerMinute);
        }
    }

    [Fact]
    public void ZeroDurationGivesNullThroughput()
    {
        var result = Metrics.Compute([Rejected(Start, StopReason.NoDrone, 0)], null, null);

        Assert.Equal(0, result.P95Ms);
        Assert.Null(result.ThroughputPerMinute);
    }

    private static Saga Delivered(DateTime createdAt, int decidedAfterMs) =>
        Finished(createdAt, decidedAfterMs, OrderStatus.Delivered, null);

    private static Saga Rejected(DateTime createdAt, StopReason reason, int decidedAfterMs = 1000) =>
        Finished(createdAt, decidedAfterMs, OrderStatus.Rejected, reason);

    private static Saga Finished(DateTime createdAt, int? decidedAfterMs, OrderStatus status, StopReason? reason) =>
        Active(createdAt, decidedAfterMs, SagaState.Done) with { StopStatus = status, StopReason = reason };

    private static Saga Active(DateTime createdAt, int? decidedAfterMs, SagaState state) => new()
    {
        OrderId = Guid.NewGuid().ToString("N"),
        UserId = "user1",
        DestX = 4,
        DestY = 3,
        Route = ["3-2", "4-2", "4-3"],
        PriceCents = 390,
        State = state,
        Pairs = [],
        FailedAttempts = [],
        CreatedAt = createdAt,
        UpdatedAt = createdAt,
        DecidedAt = decidedAfterMs is { } ms ? createdAt.AddMilliseconds(ms) : null,
    };
}
