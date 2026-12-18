using Domain;
using Xunit;

namespace Tests;

/// <summary>Snimak, checker bez pravila i <see cref="SnapshotBuilder"/> (zadatak 2.8a, db.md 10 i 11).</summary>
[Trait("Zadatak", "2.8a")]
public sealed class SnapshotBuilderTests
{
    private const long S0 = SnapshotBuilder.DefaultDepartureSlot;

    public static TheoryData<string> TypicalNames() => new(SnapshotBuilder.Typical().Keys);

    [Fact]
    public void DeliveredOrderMatchesRow6OfDbExample()
    {
        var builder = new SnapshotBuilder();
        var orderId = builder.Delivered();
        var snapshot = builder.Build();

        // db.md 10, red 6: 9610 / 0, Delivered, z0-d1 Returning do …047, slotovi …041–…043 kao istorija.
        var account = Assert.Single(snapshot.Accounts, a => a.UserId == "user1");
        Assert.Equal(9610, account.BalanceCents);
        Assert.Equal(0, account.HeldCents);

        var order = Assert.Single(snapshot.Orders);
        Assert.Equal(orderId, order.OrderId);
        Assert.Equal(OrderStatus.Delivered, order.Status);
        Assert.Equal(390, order.PriceCents);
        Assert.Equal((0L, 390L, 0L), (order.HeldCents, order.ChargedCents, order.RefundedCents));
        Assert.Equal(S0, order.DepartureSlot);

        var drone = Assert.Single(snapshot.Drones, d => d.DroneId == "z0-d1");
        Assert.Equal(DroneStatus.Returning, drone.Status);
        Assert.Equal(29957047, drone.FreeAtSlot);
        Assert.Null(drone.OrderId);
        Assert.All(snapshot.Drones.Where(d => d.DroneId != "z0-d1"), d => Assert.Equal(DroneStatus.Free, d.Status));

        Assert.Equal(
            ["3-2|000029957041", "4-2|000029957042", "4-3|000029957043"],
            snapshot.Slots.Select(cell => Keys.SlotKey(cell.SectorId, cell.Slot)));
        Assert.All(snapshot.Slots, cell =>
        {
            Assert.Equal(orderId, cell.OrderId);
            Assert.Equal("z0-d1", cell.DroneId);
            Assert.Equal(1, cell.Attempt);
            Assert.Null(cell.ClosureId);
        });

        var flight = Assert.Single(snapshot.Flights);
        Assert.Equal(FlightState.Delivered, flight.State);
        Assert.Equal(snapshot.Slots.Select(cell => (cell.SectorId, cell.Slot)), flight.Visited.Select(pass => (pass.SectorId, pass.Slot)));

        Assert.Equal(AssignmentState.Flown, Assert.Single(snapshot.Assignments).State);
        Assert.Equal(
            [LedgerType.Hold, LedgerType.Charge],
            snapshot.Ledger.Where(entry => entry.OrderId == orderId).Select(entry => entry.Type));

        var saga = Assert.Single(snapshot.Sagas);
        Assert.Equal((SagaState.Done, OrderStatus.Delivered), (saga.State, saga.StopStatus));
        Assert.Equal(0, snapshot.ActiveSagaCount);
    }

    [Fact]
    public void StormRefundMatchesSecondDbExample()
    {
        var builder = new SnapshotBuilder();
        var orderId = builder.RefundedAfterStorm();
        var snapshot = builder.Build();

        // db.md 10: oluja u …042 zatvara (4, 3) od …043; k = 2, dron slobodan u …045, račun 10000 / 0.
        var flight = Assert.Single(snapshot.Flights);
        Assert.Equal(FlightState.Aborted, flight.State);
        Assert.Equal(["3-2", "4-2"], flight.Visited.Select(pass => pass.SectorId));

        var drone = Assert.Single(snapshot.Drones, d => d.DroneId == "z0-d1");
        Assert.Equal((DroneStatus.Returning, (long?)29957045), (drone.Status, drone.FreeAtSlot));

        var closed = Assert.Single(snapshot.Slots, cell => cell.SectorId == "4-3" && cell.Slot == 29957043);
        Assert.Null(closed.OrderId);
        Assert.Equal(flight.AbortClosureId, closed.ClosureId);

        var account = Assert.Single(snapshot.Accounts, a => a.UserId == "user1");
        Assert.Equal((10000L, 0L), (account.BalanceCents, account.HeldCents));
        Assert.Contains(snapshot.Ledger, entry => entry.TxId == Keys.StormRefundTxId(orderId));

        var order = Assert.Single(snapshot.Orders);
        Assert.Equal((OrderStatus.Refunded, (StopReason?)StopReason.Storm), (order.Status, order.Reason));
        Assert.Equal((0L, 390L, 390L), (order.HeldCents, order.ChargedCents, order.RefundedCents));
    }

    [Theory]
    [InlineData(1, StopReason.InsufficientFunds)]
    [InlineData(2, StopReason.NoDrone)]
    [InlineData(3, StopReason.NoSlot)]
    [InlineData(4, StopReason.TestFailure)]
    public void RejectedOrderHasReasonOfItsStepAndNoAmounts(int step, StopReason reason)
    {
        var builder = new SnapshotBuilder();
        builder.Rejected(step);
        var snapshot = builder.Build();

        var order = Assert.Single(snapshot.Orders);
        Assert.Equal(OrderStatus.Rejected, order.Status);
        Assert.Equal(reason, order.Reason);
        Assert.Equal(step == 4 ? 4 : (int?)null, order.FailedStep);
        Assert.Equal((0L, 0L, 0L), (order.HeldCents, order.ChargedCents, order.RefundedCents));
        Assert.DoesNotContain(snapshot.Slots, cell => cell.OrderId is not null);
        Assert.All(snapshot.Drones, drone => Assert.Equal(DroneStatus.Free, drone.Status));
        Assert.All(snapshot.Accounts, account => Assert.Equal(World.InitialBalanceOf(account.UserId), account.BalanceCents));

        var saga = Assert.Single(snapshot.Sagas);
        Assert.Equal((SagaState.Done, (OrderStatus?)OrderStatus.Rejected, (StopReason?)reason),
            (saga.State, saga.StopStatus, saga.StopReason));
    }

    [Fact]
    public void CancelledAfterChargeReturnsMoneyAndFreesEverything()
    {
        var builder = new SnapshotBuilder();
        var orderId = builder.CancelledAfterCharge();
        var snapshot = builder.Build();

        var order = Assert.Single(snapshot.Orders);
        Assert.Equal((OrderStatus.Cancelled, (StopReason?)StopReason.UserCancelled), (order.Status, order.Reason));
        Assert.Equal((0L, 390L, 390L), (order.HeldCents, order.ChargedCents, order.RefundedCents));
        Assert.Equal(
            [LedgerType.Hold, LedgerType.Charge, LedgerType.Refund],
            snapshot.Ledger.Where(entry => entry.OrderId == orderId).Select(entry => entry.Type));
        Assert.Empty(snapshot.Slots);
        Assert.Equal(3, snapshot.Releases.Length);
        Assert.Equal(AssignmentState.Released, Assert.Single(snapshot.Assignments).State);
        Assert.All(snapshot.Drones, drone => Assert.Equal(DroneStatus.Free, drone.Status));
    }

    [Theory]
    [InlineData(SagaState.WaitingTakeoff, DroneStatus.Assigned, OrderStatus.Processing)]
    [InlineData(SagaState.InFlight, DroneStatus.InFlight, OrderStatus.InFlight)]
    public void SnapshotWithActiveSagaIsNotFinal(SagaState state, DroneStatus droneStatus, OrderStatus orderStatus)
    {
        var builder = new SnapshotBuilder();
        var orderId = builder.InProgress(state);
        var snapshot = builder.Build();

        Assert.Equal(1, snapshot.ActiveSagaCount);
        Assert.Equal(state, Assert.Single(snapshot.Sagas).State);
        Assert.Equal(orderStatus, Assert.Single(snapshot.Orders).Status);
        var drone = Assert.Single(snapshot.Drones, d => d.OrderId is not null);
        Assert.Equal((droneStatus, orderId), (drone.Status, drone.OrderId));
        Assert.Equal(AssignmentState.Active, Assert.Single(snapshot.Assignments).State);

        Assert.False(InvariantChecker.Check(snapshot).IsFinal);
    }

    [Theory]
    [MemberData(nameof(TypicalNames))]
    public void ResultIsFinalExactlyWhenNoSagaIsActive(string name)
    {
        var snapshot = SnapshotBuilder.Typical()[name];
        var anyActive = snapshot.Sagas.Any(saga => saga.State != SagaState.Done);

        Assert.Equal(anyActive ? 1 : 0, Math.Sign(snapshot.ActiveSagaCount));
        Assert.Equal(!anyActive, InvariantChecker.Check(snapshot).IsFinal);
    }

    [Fact]
    public void SameSnapshotWithoutActiveSagaIsFinal()
    {
        var builder = new SnapshotBuilder();
        builder.InProgress();
        var active = builder.Build();

        Assert.False(InvariantChecker.Check(active).IsFinal);
        Assert.True(InvariantChecker.Check(active with { ActiveSagaCount = 0 }).IsFinal);
    }

    [Theory]
    [MemberData(nameof(TypicalNames))]
    public void TypicalSnapshotHasUniqueKeysAndConsistentAccounts(string name)
    {
        var snapshot = SnapshotBuilder.Typical()[name];

        Assert.Equal(World.UserCount, snapshot.Accounts.Length);
        Assert.Equal(World.ZoneCount * World.DronesPerBase, snapshot.Drones.Length);
        AssertUnique(snapshot.Orders.Select(order => order.OrderId));
        AssertUnique(snapshot.Sagas.Select(saga => saga.OrderId));
        AssertUnique(snapshot.Ledger.Select(entry => entry.TxId));
        AssertUnique(snapshot.Slots.Select(cell => Keys.SlotKey(cell.SectorId, cell.Slot)));
        AssertUnique(snapshot.Releases.Select(entry => entry.Key));
        Assert.Equal(snapshot.Orders.Select(order => order.OrderId).Order(), snapshot.Sagas.Select(saga => saga.OrderId).Order());

        // Saga, narudžba i iznosi se slažu: konačno stanje sage je stanje narudžbe, a Charged prati stavku Charge.
        foreach (var saga in snapshot.Sagas)
        {
            var order = Assert.Single(snapshot.Orders, o => o.OrderId == saga.OrderId);
            Assert.Equal(saga.PriceCents, order.PriceCents);
            if (saga.State == SagaState.Done)
                Assert.Equal(saga.StopStatus, order.Status);
            Assert.Equal(saga.Charged, snapshot.Ledger.Any(entry => entry.TxId == Keys.ChargeTxId(saga.OrderId)));
        }
    }

    [Fact]
    public void ValidSnapshotsHaveNoViolations()
    {
        // Pravila dodaju zadaci 2.8b i 2.8c; ispravan snimak ni tada nema kršenja.
        Assert.All(SnapshotBuilder.Typical().Values, snapshot => Assert.Empty(InvariantChecker.Check(snapshot).Violations));
    }

    [Fact]
    public void BuilderRejectsTwoReservationsOfSameSlot()
    {
        var builder = new SnapshotBuilder();
        builder.Delivered();

        Assert.Throws<InvalidOperationException>(() => builder.Delivered(userId: "user2"));
    }

    private static void AssertUnique(IEnumerable<string> values)
    {
        var array = values.ToArray();
        Assert.Equal(array.Length, array.Distinct().Count());
    }
}
