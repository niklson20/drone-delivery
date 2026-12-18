using Domain;
using Xunit;

namespace Tests;

/// <summary>Prelazi narudžbe i sage, i razlozi (zadatak 2.6, prd.md 5.2 i 5.5, db.md 7).</summary>
[Trait("Zadatak", "2.6")]
public sealed class TransitionsTests
{
    // Tabela iz prd.md 5.2; null je „—", narudžba koja još ne postoji.
    private static readonly (OrderStatus? From, OrderStatus To)[] OrderTable =
    [
        (null, OrderStatus.Created),
        (null, OrderStatus.Rejected),
        (OrderStatus.Created, OrderStatus.Processing),
        (OrderStatus.Processing, OrderStatus.InFlight),
        (OrderStatus.InFlight, OrderStatus.Delivered),
        (OrderStatus.Processing, OrderStatus.Rejected),
        (OrderStatus.Created, OrderStatus.Cancelled),
        (OrderStatus.Processing, OrderStatus.Cancelled),
        (OrderStatus.InFlight, OrderStatus.Refunded),
    ];

    // Tabela „Prelazi" iz db.md 7, red po red.
    private static readonly (SagaState From, SagaState To)[] SagaTable =
    [
        (SagaState.Creating, SagaState.Assigning),
        (SagaState.Creating, SagaState.Done),
        (SagaState.Creating, SagaState.Compensating),
        (SagaState.Assigning, SagaState.Compensating),
        (SagaState.Reserving, SagaState.Compensating),
        (SagaState.Charging, SagaState.Compensating),
        (SagaState.Assigning, SagaState.Reserving),
        (SagaState.Reserving, SagaState.Reserving),
        (SagaState.Reserving, SagaState.Charging),
        (SagaState.Charging, SagaState.WaitingTakeoff),
        (SagaState.WaitingTakeoff, SagaState.TakingOff),
        (SagaState.WaitingTakeoff, SagaState.Compensating),
        (SagaState.TakingOff, SagaState.InFlight),
        (SagaState.TakingOff, SagaState.Compensating),
        (SagaState.InFlight, SagaState.Done),
        (SagaState.InFlight, SagaState.StormReturning),
        (SagaState.StormReturning, SagaState.Done),
        (SagaState.Compensating, SagaState.Done),
    ];

    // Konačna stanja iz prd.md 5.5.
    private static readonly Dictionary<StopReason, OrderStatus[]> ReasonStatuses = new()
    {
        [StopReason.InsufficientFunds] = [OrderStatus.Rejected],
        [StopReason.NoDrone] = [OrderStatus.Rejected],
        [StopReason.NoSlot] = [OrderStatus.Rejected],
        [StopReason.TestFailure] = [OrderStatus.Rejected],
        [StopReason.UserCancelled] = [OrderStatus.Cancelled],
        [StopReason.Storm] = [OrderStatus.Cancelled, OrderStatus.Refunded],
        [StopReason.MissedDeparture] = [OrderStatus.Cancelled],
    };

    public static TheoryData<OrderStatus?, OrderStatus> AllOrderPairs()
    {
        var data = new TheoryData<OrderStatus?, OrderStatus>();
        OrderStatus?[] froms = [null, .. Enum.GetValues<OrderStatus>().Cast<OrderStatus?>()];
        foreach (var from in froms)
            foreach (var to in Enum.GetValues<OrderStatus>())
                data.Add(from, to);
        return data;
    }

    public static TheoryData<SagaState, SagaState> AllSagaPairs()
    {
        var data = new TheoryData<SagaState, SagaState>();
        foreach (var from in Enum.GetValues<SagaState>())
            foreach (var to in Enum.GetValues<SagaState>())
                data.Add(from, to);
        return data;
    }

    public static TheoryData<StopReason, OrderStatus> AllReasonStatusPairs()
    {
        var data = new TheoryData<StopReason, OrderStatus>();
        foreach (var reason in Enum.GetValues<StopReason>())
            foreach (var status in Enum.GetValues<OrderStatus>())
                data.Add(reason, status);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllOrderPairs))]
    public void OrderTransitionIsAllowedOnlyIfInPrdTable(OrderStatus? from, OrderStatus to)
    {
        Assert.Equal(OrderTable.Contains((from, to)), OrderTransitions.IsAllowed(from, to));
    }

    [Theory]
    [MemberData(nameof(AllSagaPairs))]
    public void SagaTransitionIsAllowedOnlyIfInDbTable(SagaState from, SagaState to)
    {
        Assert.Equal(SagaTable.Contains((from, to)), SagaTransitions.IsAllowed(from, to));
    }

    [Fact]
    public void TablesCoverEveryStateAndReason()
    {
        Assert.Equal(7, Enum.GetValues<OrderStatus>().Length);
        Assert.Equal(10, Enum.GetValues<SagaState>().Length);
        Assert.Equal(Enum.GetValues<StopReason>().Order(), ReasonStatuses.Keys.Order());
    }

    [Theory]
    [MemberData(nameof(AllReasonStatusPairs))]
    public void ReasonAllowsOnlyItsFinalStates(StopReason reason, OrderStatus status)
    {
        Assert.Equal(ReasonStatuses[reason].Contains(status), Reasons.IsAllowed(reason, status));
    }

    [Theory]
    [InlineData(StopReason.InsufficientFunds, "nedovoljno sredstava na računu")]
    [InlineData(StopReason.NoDrone, "nema slobodnog drona u bazi")]
    [InlineData(StopReason.NoSlot, "nema slobodnog termina za let")]
    [InlineData(StopReason.UserCancelled, "otkazao korisnik")]
    [InlineData(StopReason.Storm, "oluja")]
    [InlineData(StopReason.MissedDeparture, "propušten polazak")]
    public void ReasonTextMatchesPrd(StopReason reason, string text)
    {
        Assert.Equal(text, Reasons.Text(reason));
    }

    [Theory]
    [Trait("Zadatak", "3.2")]
    [InlineData(OrderStatus.Created, "kreirana")]
    [InlineData(OrderStatus.Processing, "u obradi")]
    [InlineData(OrderStatus.InFlight, "u letu")]
    [InlineData(OrderStatus.Delivered, "isporučena")]
    [InlineData(OrderStatus.Rejected, "odbijena")]
    [InlineData(OrderStatus.Cancelled, "otkazana")]
    [InlineData(OrderStatus.Refunded, "vraćena")]
    public void StatusTextMatchesPrd(OrderStatus status, string text)
    {
        Assert.Equal(text, Reasons.StatusText(status));
    }

    [Fact]
    [Trait("Zadatak", "3.2")]
    public void UnknownStatusTextThrows()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Reasons.StatusText((OrderStatus)99));
    }

    [Fact]
    public void TestFailureTextContainsStep()
    {
        Assert.Equal("testni otkaz koraka 3", Reasons.Text(StopReason.TestFailure, 3));
        Assert.Equal("testni otkaz koraka 1", Reasons.Text(StopReason.TestFailure, 1));
        Assert.Equal("testni otkaz koraka 4", Reasons.Text(StopReason.TestFailure, 4));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(5)]
    public void TestFailureWithoutValidStepThrows(int? step)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Reasons.Text(StopReason.TestFailure, step));
    }

    [Fact]
    public void StepWithOtherReasonThrows()
    {
        Assert.Throws<ArgumentException>(() => Reasons.Text(StopReason.NoSlot, 3));
    }
}
