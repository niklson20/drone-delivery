using Domain;
using Xunit;

namespace Tests;

/// <summary>
/// Pravilo 3 i dodatna pravila checker-a (zadatak 2.8c, db.md 11): ispravni snimci iz
/// <see cref="SnapshotBuilder"/> nemaju kršenja, a svaki namjerno pokvaren snimak prijavljuje upravo
/// svoje pravilo i uslov (P7).
/// </summary>
[Trait("Zadatak", "2.8c")]
public sealed class MoneyAndSagaRulesTests
{
    private static readonly ViolationRule[] RulesOfTask = [ViolationRule.Money, ViolationRule.DanglingSlot, ViolationRule.DroneOfFinishedSaga];

    public static TheoryData<string> TypicalNames() => new(SnapshotBuilder.Typical().Keys);

    [Fact]
    public void CheckerFindsAllThreeRules()
    {
        Assert.IsType<MoneyRule>(InvariantChecker.Rules.Single(rule => rule.Rule == ViolationRule.Money));
        Assert.IsType<DanglingSlotRule>(InvariantChecker.Rules.Single(rule => rule.Rule == ViolationRule.DanglingSlot));
        Assert.IsType<DroneOfFinishedSagaRule>(InvariantChecker.Rules.Single(rule => rule.Rule == ViolationRule.DroneOfFinishedSaga));
        Assert.Equal(Enum.GetValues<ViolationRule>(), InvariantChecker.Rules.Select(rule => rule.Rule));
    }

    [Theory]
    [MemberData(nameof(TypicalNames))]
    public void TypicalSnapshotHasNoViolations(string name)
    {
        Assert.Empty(Violations(SnapshotBuilder.Typical()[name]));
    }

    /// <summary>Kada su gotovi 2.8b i 2.8c, ispravni snimci nemaju kršenja nijednog pravila.</summary>
    [Theory]
    [Trait("Zadatak", "2.8b")]
    [MemberData(nameof(TypicalNames))]
    public void TypicalSnapshotHasNoViolationsOfAnyRule(string name)
    {
        Assert.Empty(InvariantChecker.Check(SnapshotBuilder.Typical()[name]).Violations);
    }

    // Pravilo 3, Money: iznosi narudžbe i ledger.

    [Fact]
    public void OrderAmountsNotMatchingLedgerAreReported()
    {
        // U obradi poslije naplate je ispravno po prd.md 7, ali bez stavke Charge ledger traži C / 0 / 0.
        var (snapshot, orderId) = Build(builder => builder.InProgress(SagaState.WaitingTakeoff));
        snapshot = Recalculated(snapshot with { Ledger = snapshot.Ledger.Where(entry => entry.TxId != Keys.ChargeTxId(orderId)).ToArray() });

        AssertReported(snapshot, ViolationRule.Money, orderId, "ne odgovaraju ledger-u");
    }

    [Fact]
    public void ReleaseWithoutHoldIsReported()
    {
        var (snapshot, orderId) = Build(builder => builder.Rejected(4));
        snapshot = snapshot with { Ledger = snapshot.Ledger.Where(entry => entry.TxId != Keys.HoldTxId(orderId)).ToArray() };

        AssertReported(snapshot, ViolationRule.Money, orderId, "ne odgovaraju ledger-u");
    }

    [Fact]
    public void TwoChargesForSameOrderAreReported()
    {
        // Sa računa je skinuto 2 · C, a narudžba i dalje ima 0 / C / 0.
        var (snapshot, orderId) = Build(builder => builder.Delivered());
        snapshot = Recalculated(WithCharge(snapshot, orderId, charge => [charge, charge with { TxId = $"{charge.TxId}-2" }]));

        AssertReported(snapshot, ViolationRule.Money, orderId, "ne odgovaraju ledger-u");
        AssertReported(snapshot, ViolationRule.Money, orderId, "stavki tipa Charge je 2");
    }

    [Fact]
    public void ChargeWithDoubleAmountIsReported()
    {
        var (snapshot, orderId) = Build(builder => builder.Delivered());
        snapshot = Recalculated(WithCharge(snapshot, orderId, charge => [charge with { AmountCents = 2 * charge.AmountCents }]));

        var violations = AssertReported(snapshot, ViolationRule.Money, orderId, "ne odgovaraju ledger-u");
        Assert.Single(violations);
    }

    [Fact]
    public void TwoChargesOfHalfPriceAreReported()
    {
        // Zbir naplata je tačno C, pa iznosi odgovaraju i narudžbi i računu; sporan je samo broj stavki.
        var (snapshot, orderId) = Build(builder => builder.Delivered());
        snapshot = Recalculated(WithCharge(snapshot, orderId, charge =>
        [
            charge with { AmountCents = charge.AmountCents / 2 },
            charge with { TxId = $"{charge.TxId}-2", AmountCents = charge.AmountCents - charge.AmountCents / 2 },
        ]));

        var violations = AssertReported(snapshot, ViolationRule.Money, orderId, "stavki tipa Charge je 2");
        Assert.Single(violations);
    }

    // Pravilo 3, Money: iznosi i stanje narudžbe (prd.md 7).

    [Theory]
    [InlineData(OrderStatus.Created)]
    [InlineData(OrderStatus.Refunded)]
    public void DeliveredAmountsInAnotherStatusAreReported(OrderStatus status)
    {
        // 0 / C / 0 odgovara ledger-u, ali ne stanju.
        var (snapshot, orderId) = Build(builder => builder.Delivered());
        var reason = status == OrderStatus.Refunded ? StopReason.Storm : (StopReason?)null;
        snapshot = WithOrder(snapshot, orderId, order => order with { Status = status, Reason = reason });

        var violations = AssertReported(snapshot, ViolationRule.Money, orderId, "ne odgovaraju stanju");
        Assert.Single(violations);
    }

    [Theory]
    [InlineData(OrderStatus.Processing)]
    [InlineData(OrderStatus.InFlight)]
    public void ChargedAmountsAreAllowedInProcessingAndInFlight(OrderStatus status)
    {
        var (snapshot, orderId) = Build(builder => builder.Delivered());
        snapshot = WithOrder(snapshot, orderId, order => order with { Status = status });

        Assert.Empty(Violations(snapshot));
    }

    [Fact]
    public void CancelledAfterChargeWithoutRefundIsReported()
    {
        var (snapshot, orderId) = Build(builder => builder.CancelledAfterCharge());
        snapshot = WithOrder(snapshot, orderId, order => order with { RefundedCents = 0 });
        snapshot = Recalculated(snapshot with { Ledger = snapshot.Ledger.Where(entry => entry.TxId != Keys.RefundTxId(orderId)).ToArray() });

        AssertReported(snapshot, ViolationRule.Money, orderId, "ne odgovaraju stanju");
    }

    [Fact]
    public void RejectedOrderWithHeldAmountIsReported()
    {
        var (snapshot, orderId) = Build(builder => builder.Rejected(4));
        var price = snapshot.Orders.Single().PriceCents;
        snapshot = WithOrder(snapshot, orderId, order => order with { HeldCents = price });
        snapshot = Recalculated(snapshot with { Ledger = snapshot.Ledger.Where(entry => entry.TxId != Keys.ReleaseTxId(orderId)).ToArray() });

        AssertReported(snapshot, ViolationRule.Money, orderId, "ne odgovaraju stanju");
    }

    [Fact]
    public void RefundAndStormRefundForSameOrderAreReported()
    {
        var (snapshot, orderId) = Build(builder => builder.RefundedAfterStorm());
        var stormRefund = snapshot.Ledger.Single(entry => entry.TxId == Keys.StormRefundTxId(orderId));
        var refund = stormRefund with { TxId = Keys.RefundTxId(orderId), Type = LedgerType.Refund };
        snapshot = Recalculated(snapshot with { Ledger = [.. snapshot.Ledger, refund] });

        AssertReported(snapshot, ViolationRule.Money, orderId, "i Refund i StormRefund");
    }

    // Pravilo 3, Money: razlog.

    [Fact]
    public void ReasonForStatusWithoutReasonIsReported()
    {
        var (snapshot, orderId) = Build(builder => builder.Delivered());
        snapshot = WithOrder(snapshot, orderId, order => order with { Reason = StopReason.Storm });

        AssertReported(snapshot, ViolationRule.Money, orderId, "razlog Storm za stanje Delivered");
    }

    [Fact]
    public void ReasonOfAnotherFinalStatusIsReported()
    {
        var (snapshot, orderId) = Build(builder => builder.CancelledAfterCharge());
        snapshot = WithOrder(snapshot, orderId, order => order with { Reason = StopReason.NoDrone });

        AssertReported(snapshot, ViolationRule.Money, orderId, "razlog NoDrone za stanje Cancelled");
    }

    [Theory]
    [InlineData("odbijena")]
    [InlineData("otkazana")]
    [InlineData("vraćena")]
    public void FinalStatusWithoutReasonIsReported(string outcome)
    {
        var (snapshot, orderId) = Build(builder => outcome switch
        {
            "odbijena" => builder.Rejected(2),
            "otkazana" => builder.CancelledAfterCharge(),
            _ => builder.RefundedAfterStorm(),
        });
        snapshot = WithOrder(snapshot, orderId, order => order with { Reason = null, FailedStep = null });

        AssertReported(snapshot, ViolationRule.Money, orderId, "bez razloga");
    }

    // Pravilo 3, Money: račun.

    [Fact]
    public void BalanceNotMatchingLedgerIsReportedByUser()
    {
        var (snapshot, _) = Build(builder => builder.Delivered());
        snapshot = WithAccount(snapshot, SnapshotBuilder.DefaultUserId, account => account with { BalanceCents = account.BalanceCents + 390 });

        AssertReported(snapshot, ViolationRule.Money, SnapshotBuilder.DefaultUserId, "po ledger-u");
    }

    [Fact]
    public void HeldNotMatchingOrdersIsReportedByUser()
    {
        var (snapshot, _) = Build(builder => builder.Delivered());
        snapshot = WithAccount(snapshot, SnapshotBuilder.DefaultUserId, account => account with { HeldCents = 390 });

        AssertReported(snapshot, ViolationRule.Money, SnapshotBuilder.DefaultUserId, "zbir HeldCents narudžbi");
    }

    [Fact]
    public void HeldGreaterThanBalanceIsReportedByUser()
    {
        // Narudžba je u obradi prije naplate (C / 0 / 0), a Seed je manji od cijene.
        var (snapshot, orderId) = Build(builder => builder.InProgress(SagaState.WaitingTakeoff));
        var price = snapshot.Orders.Single().PriceCents;
        snapshot = WithOrder(snapshot, orderId, order => order with { HeldCents = price, ChargedCents = 0 });
        var ledger = snapshot.Ledger
            .Where(entry => entry.TxId != Keys.ChargeTxId(orderId))
            .Select(entry => entry.TxId == Keys.SeedTxId(SnapshotBuilder.DefaultUserId) ? entry with { AmountCents = price - 1 } : entry)
            .ToArray();
        snapshot = Recalculated(snapshot with { Ledger = ledger });

        var violations = AssertReported(snapshot, ViolationRule.Money, SnapshotBuilder.DefaultUserId, "veći od BalanceCents");
        Assert.Single(violations);
    }

    // DanglingSlot.

    [Fact]
    public void ReservationWithoutSagaIsReportedBySlotKey()
    {
        var (snapshot, orderId) = Build(builder => builder.Delivered());
        snapshot = snapshot with { Sagas = [] };

        AssertReported(snapshot, ViolationRule.DanglingSlot, SlotKeyOf(snapshot.Slots[0]), "bez sage");
        Assert.Equal(3, Violations(snapshot).Length);
        Assert.DoesNotContain(Violations(snapshot), violation => violation.Subject == orderId);
    }

    [Theory]
    [InlineData("odbijena")]
    [InlineData("otkazana")]
    public void ReservationOfRejectedOrCancelledSagaIsReported(string outcome)
    {
        var (snapshot, orderId) = Build(builder => outcome == "odbijena" ? builder.Rejected(4) : builder.CancelledAfterCharge());
        var pair = snapshot.Sagas.Single().Pairs[0];
        var cell = new SlotCell { SectorId = pair.SectorId, Slot = pair.Slot, OrderId = orderId, DroneId = "z0-d1", Attempt = 1 };
        snapshot = snapshot with { Slots = [.. snapshot.Slots, cell] };

        AssertReported(snapshot, ViolationRule.DanglingSlot, SlotKeyOf(cell), "Done sa");
    }

    [Fact]
    public void ReservationOfRefundedSagaNotInVisitedIsReported()
    {
        // Treći sektor rute je zatvoren od s0 + 2, a dron je prošao samo prva dva (db.md 10).
        var (snapshot, orderId) = Build(builder => builder.RefundedAfterStorm());
        var pair = snapshot.Sagas.Single().Pairs[2];
        var index = Array.FindIndex(snapshot.Slots, cell => cell.SectorId == pair.SectorId && cell.Slot == pair.Slot);
        snapshot = snapshot with
        {
            Slots = Replace(snapshot.Slots, index, cell => cell with { OrderId = orderId, DroneId = "z0-d1", Attempt = 1 }),
        };

        AssertReported(snapshot, ViolationRule.DanglingSlot, SlotKeyOf(snapshot.Slots[index]), "nije u Visited");
        Assert.Single(Violations(snapshot));
    }

    [Fact]
    public void ReservationOfDeliveredSagaInFutureSlotIsReported()
    {
        var (snapshot, orderId) = Build(builder => builder.Delivered());
        var cell = new SlotCell { SectorId = "4-3", Slot = snapshot.CurrentSlot, OrderId = orderId, DroneId = "z0-d1", Attempt = 1 };
        snapshot = snapshot with { Slots = [.. snapshot.Slots, cell] };

        AssertReported(snapshot, ViolationRule.DanglingSlot, SlotKeyOf(cell), "slot nije prošao");
        Assert.Single(Violations(snapshot));
    }

    [Fact]
    public void ReservationFromEarlierAttemptIsReported()
    {
        // Saga u toku je u prvom pokušaju, a red je iz drugog.
        var (snapshot, _) = Build(builder => builder.InProgress(SagaState.WaitingTakeoff));
        snapshot = snapshot with { Sagas = Replace(snapshot.Sagas, 0, saga => saga with { Attempt = 2 }) };

        AssertReported(snapshot, ViolationRule.DanglingSlot, SlotKeyOf(snapshot.Slots[0]), "tekući pokušaj sage je 2");
        Assert.Equal(snapshot.Slots.Length, Violations(snapshot).Length);
    }

    // DroneOfFinishedSaga.

    [Theory]
    [InlineData(DroneStatus.Assigned)]
    [InlineData(DroneStatus.InFlight)]
    public void DroneOfDoneSagaIsReportedByDrone(DroneStatus status)
    {
        var (snapshot, orderId) = Build(builder => builder.Delivered());
        snapshot = snapshot with
        {
            Drones = snapshot.Drones
                .Select(drone => drone.DroneId == "z0-d1" ? drone with { Status = status, OrderId = orderId, FreeAtSlot = null } : drone)
                .ToArray(),
        };

        AssertReported(snapshot, ViolationRule.DroneOfFinishedSaga, "z0-d1", $"dron {status}");
        Assert.Single(Violations(snapshot));
    }

    [Fact]
    public void ActiveAssignmentOfDoneSagaIsReportedByOrder()
    {
        var (snapshot, orderId) = Build(builder => builder.CancelledAfterCharge());
        snapshot = snapshot with { Assignments = Replace(snapshot.Assignments, 0, a => a with { State = AssignmentState.Active }) };

        AssertReported(snapshot, ViolationRule.DroneOfFinishedSaga, orderId, "dodjela Active");
        Assert.Single(Violations(snapshot));
    }

    private static (SystemSnapshot Snapshot, string OrderId) Build(Func<SnapshotBuilder, string> add)
    {
        var builder = new SnapshotBuilder();
        var orderId = add(builder);
        return (builder.Build(), orderId);
    }

    private static SystemSnapshot WithOrder(SystemSnapshot snapshot, string orderId, Func<Order, Order> change) =>
        snapshot with { Orders = snapshot.Orders.Select(order => order.OrderId == orderId ? change(order) : order).ToArray() };

    private static SystemSnapshot WithAccount(SystemSnapshot snapshot, string userId, Func<Account, Account> change) =>
        snapshot with { Accounts = snapshot.Accounts.Select(account => account.UserId == userId ? change(account) : account).ToArray() };

    /// <summary>Snimak u kojem je stavka Charge narudžbe zamijenjena datim stavkama.</summary>
    private static SystemSnapshot WithCharge(SystemSnapshot snapshot, string orderId, Func<LedgerEntry, LedgerEntry[]> change) =>
        snapshot with
        {
            Ledger = snapshot.Ledger.SelectMany(entry => entry.TxId == Keys.ChargeTxId(orderId) ? change(entry) : [entry]).ToArray(),
        };

    /// <summary>
    /// Računi ponovo izračunati iz izmijenjenog <c>ledger</c>-a i narudžbi, kao u <see cref="SnapshotBuilder.Build"/>,
    /// da pokvarena narudžba ne pokvari usput i račun.
    /// </summary>
    private static SystemSnapshot Recalculated(SystemSnapshot snapshot) =>
        snapshot with
        {
            Accounts = snapshot.Accounts.Select(account =>
            {
                var entries = snapshot.Ledger.Where(entry => entry.UserId == account.UserId).ToArray();
                long Sum(params LedgerType[] types) => entries.Where(entry => types.Contains(entry.Type)).Sum(entry => entry.AmountCents);

                return account with
                {
                    BalanceCents = Sum(LedgerType.Seed, LedgerType.Refund, LedgerType.StormRefund) - Sum(LedgerType.Charge),
                    HeldCents = snapshot.Orders.Where(order => order.UserId == account.UserId).Sum(order => order.HeldCents),
                };
            }).ToArray(),
        };

    private static string SlotKeyOf(SlotCell cell) => Keys.SlotKey(cell.SectorId, cell.Slot);

    private static T[] Replace<T>(T[] items, int index, Func<T, T> change) =>
        items.Select((item, i) => i == index ? change(item) : item).ToArray();

    /// <summary>Kršenja pravila ovog zadatka; pravila iz 2.8b se ovdje ne gledaju.</summary>
    private static Violation[] Violations(SystemSnapshot snapshot) =>
        InvariantChecker.Check(snapshot).Violations.Where(violation => RulesOfTask.Contains(violation.Rule)).ToArray();

    /// <summary>
    /// Snimak prijavljuje samo očekivano pravilo, a među kršenjima je očekivani Subject sa uslovom
    /// koji <paramref name="details"/> opisuje.
    /// </summary>
    private static Violation[] AssertReported(SystemSnapshot snapshot, ViolationRule rule, string subject, string details)
    {
        var violations = Violations(snapshot);

        Assert.NotEmpty(violations);
        Assert.All(violations, violation => Assert.Equal(rule, violation.Rule));
        Assert.Contains(violations, violation => violation.Subject == subject && violation.Details.Contains(details, StringComparison.Ordinal));
        return violations;
    }
}
