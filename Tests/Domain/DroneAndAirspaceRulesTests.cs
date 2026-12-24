using Domain;
using Xunit;

namespace Tests;

/// <summary>
/// Pravila 1, 2 i 4 checker-a (zadatak 2.8b, db.md 11): ispravni snimci iz <see cref="SnapshotBuilder"/>
/// nemaju kršenja, a svaki namjerno pokvaren snimak prijavljuje upravo svoje pravilo (P7).
/// </summary>
[Trait("Zadatak", "2.8b")]
public sealed class DroneAndAirspaceRulesTests
{
    private static readonly ViolationRule[] RulesOfTask = [ViolationRule.SlotConflict, ViolationRule.DroneState, ViolationRule.ClosedSector];

    public static TheoryData<string> TypicalNames() => new(SnapshotBuilder.Typical().Keys);

    [Fact]
    public void CheckerFindsAllThreeRules()
    {
        var rules = InvariantChecker.Rules.Select(rule => rule.Rule).ToArray();

        Assert.Contains(ViolationRule.SlotConflict, rules);
        Assert.Contains(ViolationRule.DroneState, rules);
        Assert.Contains(ViolationRule.ClosedSector, rules);
        Assert.IsType<SlotConflictRule>(InvariantChecker.Rules.Single(rule => rule.Rule == ViolationRule.SlotConflict));
        Assert.IsType<DroneStateRule>(InvariantChecker.Rules.Single(rule => rule.Rule == ViolationRule.DroneState));
        Assert.IsType<ClosedSectorRule>(InvariantChecker.Rules.Single(rule => rule.Rule == ViolationRule.ClosedSector));
    }

    [Theory]
    [MemberData(nameof(TypicalNames))]
    public void TypicalSnapshotHasNoViolations(string name)
    {
        Assert.Empty(Violations(SnapshotBuilder.Typical()[name]));
    }

    // Pravilo 1, SlotConflict.

    [Fact]
    public void TwoFlightsInSamePairAreReportedBySlotKey()
    {
        var (snapshot, orderId) = Delivered();
        var flight = snapshot.Flights.Single();
        var other = flight with { OrderId = Keys.OrderId("user2", "drugi-let"), DroneId = "z0-d2" };
        snapshot = snapshot with { Flights = [flight, other] };

        var pass = flight.Visited[1];
        AssertReported(snapshot, ViolationRule.SlotConflict, Keys.SlotKey(pass.SectorId, pass.Slot));
        Assert.DoesNotContain(Violations(snapshot), violation => violation.Subject == orderId);
    }

    [Fact]
    public void PairWithoutSlotRowIsReportedByOrder()
    {
        var (snapshot, orderId) = Delivered();
        snapshot = snapshot with { Slots = snapshot.Slots.Skip(1).ToArray() };

        AssertReported(snapshot, ViolationRule.SlotConflict, orderId);
    }

    [Fact]
    public void PairHeldByAnotherOrderIsReportedByOrder()
    {
        var (snapshot, orderId) = Delivered();
        snapshot = snapshot with
        {
            Slots = Replace(snapshot.Slots, 2, cell => cell with { OrderId = Keys.OrderId("user2", "tudji") }),
        };

        AssertReported(snapshot, ViolationRule.SlotConflict, orderId);
    }

    // Pravilo 2, DroneState.

    [Fact]
    public void FreeDroneWithOrderIdIsReported()
    {
        var (snapshot, orderId) = Delivered();
        snapshot = WithDrone(snapshot, "z1-d1", drone => drone with { OrderId = orderId });

        AssertReported(snapshot, ViolationRule.DroneState, "z1-d1");
    }

    [Fact]
    public void FreeDroneWithFreeAtSlotIsReported()
    {
        var (snapshot, _) = Delivered();
        snapshot = WithDrone(snapshot, "z1-d1", drone => drone with { FreeAtSlot = snapshot.CurrentSlot + 1 });

        AssertReported(snapshot, ViolationRule.DroneState, "z1-d1");
    }

    [Theory]
    [InlineData(AssignmentState.Released)]
    [InlineData(AssignmentState.Flown)]
    public void AssignedDroneWithoutActiveAssignmentIsReported(AssignmentState state)
    {
        var (snapshot, droneId) = InProgress(SagaState.WaitingTakeoff);
        snapshot = snapshot with { Assignments = Replace(snapshot.Assignments, 0, a => a with { State = state }) };

        AssertReported(snapshot, ViolationRule.DroneState, droneId);
    }

    [Fact]
    public void AssignedDroneWhoseAssignmentHasAnotherDroneIsReported()
    {
        var (snapshot, droneId) = InProgress(SagaState.WaitingTakeoff);
        snapshot = snapshot with { Assignments = Replace(snapshot.Assignments, 0, a => a with { DroneId = "z0-d3" }) };

        AssertReported(snapshot, ViolationRule.DroneState, droneId);
    }

    [Fact]
    public void AssignedDroneWithoutOrderIdIsReported()
    {
        var (snapshot, droneId) = InProgress(SagaState.WaitingTakeoff);
        snapshot = WithDrone(snapshot, droneId, drone => drone with { OrderId = null });

        AssertReported(snapshot, ViolationRule.DroneState, droneId);
    }

    [Theory]
    [InlineData(FlightState.Delivered)]
    [InlineData(FlightState.Aborted)]
    public void InFlightDroneWithoutFlightInFlightIsReported(FlightState state)
    {
        var (snapshot, droneId) = InProgress(SagaState.InFlight);
        snapshot = snapshot with { Flights = Replace(snapshot.Flights, 0, f => f with { State = state }) };

        AssertReported(snapshot, ViolationRule.DroneState, droneId);
    }

    [Fact]
    public void InFlightDroneWithoutAnyFlightIsReported()
    {
        var (snapshot, droneId) = InProgress(SagaState.InFlight);
        snapshot = snapshot with { Flights = [] };

        AssertReported(snapshot, ViolationRule.DroneState, droneId);
    }

    [Fact]
    public void ReturningDroneWithOrderIdIsReported()
    {
        var (snapshot, orderId) = Delivered();
        snapshot = WithDrone(snapshot, "z0-d1", drone => drone with { OrderId = orderId });

        AssertReported(snapshot, ViolationRule.DroneState, "z0-d1");
    }

    [Fact]
    public void ReturningDroneWithoutFreeAtSlotIsReported()
    {
        var (snapshot, _) = Delivered();
        snapshot = WithDrone(snapshot, "z0-d1", drone => drone with { FreeAtSlot = null });

        AssertReported(snapshot, ViolationRule.DroneState, "z0-d1");
    }

    [Fact]
    public void ReturningDroneMoreThanOneSlotAfterFreeAtSlotIsReported()
    {
        var (snapshot, _) = Delivered();
        var freeAtSlot = snapshot.Drones.Single(drone => drone.DroneId == "z0-d1").FreeAtSlot!.Value;

        // U slotu FreeAtSlot + 1 pozadinska petlja još može kasniti; tek poslije toga je kršenje.
        Assert.Empty(Violations(snapshot with { CurrentSlot = freeAtSlot + 1 }));
        AssertReported(snapshot with { CurrentSlot = freeAtSlot + 2 }, ViolationRule.DroneState, "z0-d1");
    }

    [Fact]
    public void SameOrderOnTwoDronesIsReportedByOrder()
    {
        var builder = new SnapshotBuilder();
        var orderId = builder.InProgress(SagaState.WaitingTakeoff);
        var snapshot = builder.Build();
        snapshot = WithDrone(snapshot, "z0-d2", drone => drone with { Status = DroneStatus.Assigned, OrderId = orderId });

        AssertReported(snapshot, ViolationRule.DroneState, orderId);
    }

    [Fact]
    public void TwoActiveAssignmentsOfOneDroneAreReportedByDrone()
    {
        var (snapshot, droneId) = InProgress(SagaState.WaitingTakeoff);
        var second = new Assignment { OrderId = Keys.OrderId("user2", "druga-dodjela"), DroneId = droneId, State = AssignmentState.Active };
        snapshot = snapshot with { Assignments = [.. snapshot.Assignments, second] };

        AssertReported(snapshot, ViolationRule.DroneState, droneId);
    }

    [Fact]
    public void InFlightFlightWithFreeDroneIsReportedByOrder()
    {
        // Saga je Done i dron je Free, a samo je let ostao InFlight.
        var (snapshot, orderId) = Delivered();
        snapshot = WithDrone(snapshot, "z0-d1", drone => drone with { Status = DroneStatus.Free, FreeAtSlot = null });
        snapshot = snapshot with { Flights = Replace(snapshot.Flights, 0, f => f with { State = FlightState.InFlight }) };

        AssertReported(snapshot, ViolationRule.DroneState, orderId);
        Assert.Contains("dron z0-d1 je Free", Assert.Single(Violations(snapshot)).Details, StringComparison.Ordinal);
    }

    [Fact]
    public void InFlightFlightWithAssignedDroneOfSameOrderIsReportedByOrder()
    {
        // Dron ima OrderId tog leta i Active dodjelu, pa je sporno samo njegovo stanje.
        var (snapshot, droneId) = InProgress(SagaState.InFlight);
        snapshot = WithDrone(snapshot, droneId, drone => drone with { Status = DroneStatus.Assigned });

        AssertReported(snapshot, ViolationRule.DroneState, snapshot.Flights.Single().OrderId);
        Assert.Contains($"dron {droneId} je Assigned", Assert.Single(Violations(snapshot)).Details, StringComparison.Ordinal);
    }

    [Fact]
    public void InFlightFlightWhoseDroneFliesAnotherOrderIsReportedByOrder()
    {
        // Drugi let odgovara dronu, pa je sporan samo prvi. Visited je prazan da se ne prijavi i SlotConflict.
        var builder = new SnapshotBuilder();
        var orderId = builder.InProgress(SagaState.InFlight);
        var snapshot = builder.Build();
        var flight = snapshot.Flights.Single();
        var other = flight with { OrderId = Keys.OrderId("user2", "drugi-let"), Visited = [] };
        snapshot = WithDrone(snapshot, flight.DroneId, drone => drone with { OrderId = other.OrderId });
        snapshot = snapshot with { Flights = [flight, other] };

        AssertReported(snapshot, ViolationRule.DroneState, orderId);
        Assert.Contains($"dron {flight.DroneId} je InFlight sa OrderId {other.OrderId}", Assert.Single(Violations(snapshot)).Details, StringComparison.Ordinal);
    }

    [Fact]
    public void InFlightFlightWithoutDroneIsReportedByOrder()
    {
        var builder = new SnapshotBuilder();
        var orderId = builder.InProgress(SagaState.InFlight);
        var snapshot = builder.Build();
        var droneId = snapshot.Flights.Single().DroneId;
        snapshot = snapshot with { Drones = snapshot.Drones.Where(drone => drone.DroneId != droneId).ToArray() };

        AssertReported(snapshot, ViolationRule.DroneState, orderId);
        Assert.Contains($"dron {droneId} ne postoji", Assert.Single(Violations(snapshot)).Details, StringComparison.Ordinal);
    }

    // Pravilo 4, ClosedSector.

    [Fact]
    public void VisitedPairWithClosureIdIsReportedByOrder()
    {
        var (snapshot, orderId) = Delivered();
        snapshot = snapshot with
        {
            Slots = Replace(snapshot.Slots, 1, cell => cell with { ClosureId = Keys.ClosureId(Guid.Empty) }),
        };

        AssertReported(snapshot, ViolationRule.ClosedSector, orderId);
    }

    [Fact]
    public void AbortedFlightBeforeClosedSectorHasNoViolation()
    {
        var builder = new SnapshotBuilder();
        var orderId = builder.RefundedAfterStorm();
        var snapshot = builder.Build();

        // Zatvoren je treći sektor rute, a dron je prošao samo prva dva (db.md 10).
        Assert.Contains(snapshot.Slots, cell => cell.ClosureId is not null);
        Assert.DoesNotContain(Violations(snapshot), violation => violation.Subject == orderId);
    }

    private static (SystemSnapshot Snapshot, string OrderId) Delivered()
    {
        var builder = new SnapshotBuilder();
        var orderId = builder.Delivered();
        return (builder.Build(), orderId);
    }

    private static (SystemSnapshot Snapshot, string DroneId) InProgress(SagaState state)
    {
        var builder = new SnapshotBuilder();
        var orderId = builder.InProgress(state);
        var snapshot = builder.Build();
        return (snapshot, snapshot.Drones.Single(drone => drone.OrderId == orderId).DroneId);
    }

    private static SystemSnapshot WithDrone(SystemSnapshot snapshot, string droneId, Func<Drone, Drone> change) =>
        snapshot with
        {
            Drones = snapshot.Drones.Select(drone => drone.DroneId == droneId ? change(drone) : drone).ToArray(),
        };

    private static T[] Replace<T>(T[] items, int index, Func<T, T> change) =>
        items.Select((item, i) => i == index ? change(item) : item).ToArray();

    /// <summary>Kršenja pravila ovog zadatka; pravila iz 2.8c se ovdje ne gledaju.</summary>
    private static Violation[] Violations(SystemSnapshot snapshot) =>
        InvariantChecker.Check(snapshot).Violations.Where(violation => RulesOfTask.Contains(violation.Rule)).ToArray();

    /// <summary>Snimak prijavljuje samo očekivano pravilo, i među kršenjima je očekivani Subject.</summary>
    private static void AssertReported(SystemSnapshot snapshot, ViolationRule rule, string subject)
    {
        var violations = Violations(snapshot);

        Assert.NotEmpty(violations);
        Assert.All(violations, violation => Assert.Equal(rule, violation.Rule));
        Assert.Contains(violations, violation => violation.Subject == subject && violation.Details.Length > 0);
    }
}
