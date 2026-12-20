using System.Collections;
using System.Reflection;
using System.Runtime.Serialization;
using Domain;
using Xunit;

namespace Tests;

/// <summary>
/// Zapisi iz db.md 4–7 (zadatak 2.5): svaki zapis, popunjen vrijednostima koje nisu
/// podrazumijevane, prolazi kroz DataContractSerializer i nazad bez gubitka.
/// </summary>
[Trait("Zadatak", "2.5")]
public sealed class RecordsTests
{
    private const string OrderId = "9f2c0b6a5d4e3f2a1b0c9d8e7f6a5b4c";
    private const string ClosureId = "0f8fad5b-d9cb-469f-a165-70867728950e";

    private static readonly DateTime CreatedAt = new(2026, 12, 17, 13, 59, 41, 123, DateTimeKind.Utc);
    private static readonly DateTime UpdatedAt = new(2026, 12, 17, 14, 3, 0, 456, DateTimeKind.Utc);

    private static readonly StormNotice Notice = new()
    {
        ClosureId = ClosureId,
        OrderId = OrderId,
        Attempt = 2,
        SectorId = "4-3",
        Slot = 29957043,
    };

    private static readonly DroneEvent Aborted = new()
    {
        OrderId = OrderId,
        Type = DroneEventType.Aborted,
        AbortK = 2,
        ClosureId = ClosureId,
    };

    /// <summary>Po jedan primjer za svaki zapis; nijedno svojstvo nema podrazumijevanu vrijednost.</summary>
    private static readonly IReadOnlyDictionary<Type, object> Samples = new object[]
    {
        new Account { UserId = "user1", BalanceCents = 9610, HeldCents = 390 },
        new Order
        {
            OrderId = OrderId,
            UserId = "user1",
            DestX = 4,
            DestY = 3,
            PriceCents = 390,
            Status = OrderStatus.Rejected,
            Reason = StopReason.TestFailure,
            FailedStep = 3,
            HeldCents = 390,
            ChargedCents = 390,
            RefundedCents = 390,
            DepartureSlot = 29957041,
            CreatedAt = CreatedAt,
            UpdatedAt = UpdatedAt,
        },
        new LedgerEntry
        {
            TxId = OrderId + ":storm-refund",
            OrderId = OrderId,
            UserId = "user1",
            Type = LedgerType.StormRefund,
            AmountCents = 390,
            At = UpdatedAt,
        },
        new Drone { DroneId = "z0-d1", Status = DroneStatus.Returning, OrderId = OrderId, FreeAtSlot = 29957047 },
        new Assignment { OrderId = OrderId, DroneId = "z0-d1", State = AssignmentState.Flown },
        new SectorPass { SectorId = "4-2", Slot = 29957042 },
        new Flight
        {
            OrderId = OrderId,
            DroneId = "z0-d1",
            Route = ["3-2", "4-2", "4-3"],
            DepartureSlot = 29957041,
            Visited =
            [
                new SectorPass { SectorId = "3-2", Slot = 29957041 },
                new SectorPass { SectorId = "4-2", Slot = 29957042 },
            ],
            State = FlightState.Aborted,
            AbortClosureId = ClosureId,
        },
        Aborted,
        new SlotCell
        {
            SectorId = "4-3",
            Slot = 29957043,
            OrderId = OrderId,
            DroneId = "z0-d1",
            Attempt = 3,
            ClosureId = ClosureId,
        },
        new ReleaseMark { Slot = 29957043, ReleasedAt = UpdatedAt },
        new ReleaseEntry
        {
            Key = Keys.ReleaseKey(OrderId, 3, "4-3"),
            Mark = new ReleaseMark { Slot = 29957043, ReleasedAt = UpdatedAt },
        },
        new Closure { ClosureId = ClosureId, SectorId = "4-3", FromSlot = 29957043, ToSlot = 29957052, AffectedOrders = 2, CreatedAt = CreatedAt },
        Notice,
        new ReservedPair { SectorId = "4-3", Slot = 29957043, State = PairState.Released },
        new FailedAttempt { Attempt = 1, SectorId = "4-2", Slot = 29957042, Cause = ReserveOutcome.Closed, ClosureId = ClosureId },
        new Saga
        {
            OrderId = OrderId,
            UserId = "user1",
            DestX = 4,
            DestY = 3,
            Route = ["3-2", "4-2", "4-3"],
            PriceCents = 390,
            State = SagaState.Compensating,
            DroneId = "z0-d1",
            Attempt = 2,
            DepartureSlot = 29957042,
            Pairs =
            [
                new ReservedPair { SectorId = "3-2", Slot = 29957042, State = PairState.Reserved },
                new ReservedPair { SectorId = "4-2", Slot = 29957043, State = PairState.Pending },
                new ReservedPair { SectorId = "4-3", Slot = 29957044, State = PairState.Released },
            ],
            Charged = true,
            CompensationStep = CompensationStep.ReleaseSlots,
            FailedAttempts =
            [
                new FailedAttempt { Attempt = 1, SectorId = "4-2", Slot = 29957042, Cause = ReserveOutcome.Taken, ClosureId = ClosureId },
            ],
            StopStatus = OrderStatus.Cancelled,
            StopReason = StopReason.Storm,
            StormClosureId = ClosureId,
            AbortK = 2,
            FailStep = 4,
            ReserveDelayMs = 1500,
            DepartureDelaySlots = 3,
            CreatedAt = CreatedAt,
            UpdatedAt = UpdatedAt,
            DecidedAt = UpdatedAt,
        },
        new Signal
        {
            Type = SignalType.Flight,
            At = UpdatedAt,
            IdempotencyKey = "3f1b7c2e-8a4d-4e6f-9b0a-1c2d3e4f5a6b",
            Storm = Notice,
            Flight = Aborted,
        },
    }.ToDictionary(sample => sample.GetType());

    public static TheoryData<string> SampleNames() => new(Samples.Keys.Select(type => type.Name));

    private static object Sample(string name) => Samples.Single(pair => pair.Key.Name == name).Value;

    private static IEnumerable<PropertyInfo> DataMembers(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.IsDefined(typeof(DataMemberAttribute)));

    [Fact]
    public void EveryRecordInDomainHasSample()
    {
        var records = typeof(Order).Assembly.GetTypes()
            .Where(type => type.IsDefined(typeof(DataContractAttribute), inherit: false))
            .Select(type => type.Name)
            .Order();

        Assert.Equal(records, Samples.Keys.Select(type => type.Name).Order());
    }

    [Theory]
    [MemberData(nameof(SampleNames))]
    public void SampleHasNoDefaultValues(string name)
    {
        var sample = Sample(name);
        Assert.All(DataMembers(sample.GetType()), property =>
        {
            var value = property.GetValue(sample);
            Assert.False(IsDefault(value), $"{name}.{property.Name} ima podrazumijevanu vrijednost.");
        });
    }

    [Theory]
    [MemberData(nameof(SampleNames))]
    public void RecordSurvivesDataContractRoundTrip(string name)
    {
        var sample = Sample(name);
        var serializer = new DataContractSerializer(sample.GetType());

        using var stream = new MemoryStream();
        serializer.WriteObject(stream, sample);
        stream.Position = 0;
        var copy = serializer.ReadObject(stream);

        Assert.NotNull(copy);
        Assert.NotSame(sample, copy);
        AssertSameValue(sample, copy, name);
    }

    private static bool IsDefault(object? value) => value switch
    {
        null => true,
        Array array => array.Length == 0,
        Enum e => Convert.ToInt64(e) == 0,
        DateTime time => time == default,
        _ when value.GetType().IsValueType => value.Equals(Activator.CreateInstance(value.GetType())),
        _ => false,
    };

    /// <summary>Poređenje po vrijednosti svih [DataMember] svojstava, uključujući elemente nizova.</summary>
    private static void AssertSameValue(object? expected, object? actual, string path)
    {
        if (expected is null || actual is null)
        {
            Assert.True(expected is null && actual is null, $"{path}: {expected ?? "null"} ≠ {actual ?? "null"}");
            return;
        }

        Assert.Equal(expected.GetType(), actual.GetType());

        if (expected is DateTime expectedTime)
        {
            var actualTime = (DateTime)actual;
            Assert.True(expectedTime.Ticks == actualTime.Ticks && expectedTime.Kind == actualTime.Kind,
                $"{path}: {expectedTime:o} ({expectedTime.Kind}) ≠ {actualTime:o} ({actualTime.Kind})");
        }
        else if (expected is Array expectedArray)
        {
            var actualArray = (Array)actual;
            Assert.True(expectedArray.Length == actualArray.Length, $"{path}: dužina {expectedArray.Length} ≠ {actualArray.Length}");
            for (var i = 0; i < expectedArray.Length; i++)
                AssertSameValue(expectedArray.GetValue(i), actualArray.GetValue(i), $"{path}[{i}]");
        }
        else if (expected.GetType().IsDefined(typeof(DataContractAttribute), inherit: false))
        {
            foreach (var property in DataMembers(expected.GetType()))
                AssertSameValue(property.GetValue(expected), property.GetValue(actual), $"{path}.{property.Name}");
        }
        else
        {
            Assert.False(expected is IEnumerable and not string, $"{path}: kolekcija koja nije niz.");
            Assert.True(Equals(expected, actual), $"{path}: {expected} ≠ {actual}");
        }
    }
}
