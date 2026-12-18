using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Charge, RefundCharge i StormRefund u OrderService-u (zadatak 3.3b, db.md 4). Svaki test koristi
/// svoje <c>test-{guid}</c> korisnike i nove orderId-jeve, a na kraju provjerava da checker nad
/// snimkom OrderService-a ne prijavljuje kršenje pravila 3. Prije pokretanja:
/// <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "3.3b")]
public sealed class OrderMoneyTests
{
    // Odredište iz primjera u db.md 10: d = 3, cijena 390 centi.
    private static readonly Sector Destination = new(4, 3);
    private static readonly long Price = RoutePlanner.Plan(Destination).Plan!.PriceCents;

    private readonly Proxies _proxies = new(Cluster.CallTimeout);

    [Fact]
    public async Task RepeatedCallsHaveSameOutcomeAndEffect()
    {
        var userId = await NewUserAsync(World.InitialBalanceCents);

        // Naplata i povrat, pa otkazivanje.
        var refunded = await NewProcessingOrderAsync(userId);
        var departureSlot = FutureSlot();
        Assert.Equal(ChargeOutcome.Charged, (await ChargeAsync(userId, refunded, departureSlot)).Outcome);
        var afterCharge = await StateAsync(userId);
        Assert.Equal(ChargeOutcome.Charged, (await ChargeAsync(userId, refunded, departureSlot)).Outcome);
        Assert.Equal(afterCharge, await StateAsync(userId));

        Assert.Equal(RefundChargeOutcome.Ok, (await RefundChargeAsync(userId, refunded)).Outcome);
        var afterRefund = await StateAsync(userId);
        Assert.Equal(RefundChargeOutcome.Ok, (await RefundChargeAsync(userId, refunded)).Outcome);
        Assert.Equal(afterRefund, await StateAsync(userId));

        // I poslije konačnog stanja ponovljeni Charge i RefundCharge nalaze svoje stavke.
        Assert.Equal(FinishUnflownOutcome.Ok,
            (await FinishUnflownAsync(Finish(userId, refunded, OrderStatus.Cancelled, StopReason.UserCancelled))).Outcome);
        var afterFinish = await StateAsync(userId);
        Assert.Equal(ChargeOutcome.Charged, (await ChargeAsync(userId, refunded, departureSlot)).Outcome);
        Assert.Equal(RefundChargeOutcome.Ok, (await RefundChargeAsync(userId, refunded)).Outcome);
        Assert.Equal(afterFinish, await StateAsync(userId));

        // Naplata, let i povrat zbog oluje.
        var stormed = await NewProcessingOrderAsync(userId);
        Assert.Equal(ChargeOutcome.Charged, (await ChargeAsync(userId, stormed, FutureSlot())).Outcome);
        Assert.Equal(SetStatusOutcome.Ok, (await SetStatusAsync(userId, stormed, OrderStatus.InFlight)).Outcome);
        Assert.Equal(StormRefundOutcome.Ok, (await StormRefundAsync(userId, stormed)).Outcome);
        var afterStorm = await StateAsync(userId);
        Assert.Equal(StormRefundOutcome.Ok, (await StormRefundAsync(userId, stormed)).Outcome);
        Assert.Equal(afterStorm, await StateAsync(userId));

        await AssertNoMoneyViolationsAsync();
    }

    [Fact]
    public async Task ChargeRefundAndCancelRestoreAccount()
    {
        var userId = await NewUserAsync(World.InitialBalanceCents);
        var before = (await StateAsync(userId)).Account;
        var orderId = await NewProcessingOrderAsync(userId);
        var departureSlot = FutureSlot();

        Assert.Equal(ChargeOutcome.Charged, (await ChargeAsync(userId, orderId, departureSlot)).Outcome);
        var charged = await StateAsync(userId);
        Assert.Equal(before.BalanceCents - Price, charged.Account.BalanceCents);
        Assert.Equal(0, charged.Account.HeldCents);
        var chargedOrder = Assert.Single(charged.Orders);
        AssertAmounts(chargedOrder, 0, Price, 0);
        Assert.Equal(departureSlot, chargedOrder.DepartureSlot);

        Assert.Equal(RefundChargeOutcome.Ok, (await RefundChargeAsync(userId, orderId)).Outcome);
        Assert.Equal(FinishUnflownOutcome.Ok,
            (await FinishUnflownAsync(Finish(userId, orderId, OrderStatus.Cancelled, StopReason.UserCancelled))).Outcome);

        var after = await StateAsync(userId);
        Assert.Equal(before, after.Account);

        var order = Assert.Single(after.Orders);
        Assert.Equal(OrderStatus.Cancelled, order.Status);
        Assert.Equal(StopReason.UserCancelled, order.Reason);
        AssertAmounts(order, 0, Price, Price);

        // Blokada je potrošena naplatom, pa FinishUnflown ne upisuje Release.
        AssertLedger(after, orderId, LedgerType.Hold, LedgerType.Charge, LedgerType.Refund);

        await AssertNoMoneyViolationsAsync();
    }

    [Fact]
    public async Task StormRefundAfterFlightRefundsOrder()
    {
        var userId = await NewUserAsync(World.InitialBalanceCents);
        var before = (await StateAsync(userId)).Account;
        var orderId = await NewProcessingOrderAsync(userId);

        Assert.Equal(ChargeOutcome.Charged, (await ChargeAsync(userId, orderId, FutureSlot())).Outcome);
        Assert.Equal(SetStatusOutcome.Ok, (await SetStatusAsync(userId, orderId, OrderStatus.InFlight)).Outcome);
        Assert.Equal(StormRefundOutcome.Ok, (await StormRefundAsync(userId, orderId)).Outcome);

        var after = await StateAsync(userId);
        Assert.Equal(before, after.Account);

        var order = Assert.Single(after.Orders);
        Assert.Equal(OrderStatus.Refunded, order.Status);
        Assert.Equal(StopReason.Storm, order.Reason);
        Assert.Null(order.FailedStep);
        AssertAmounts(order, 0, Price, Price);

        var stormRefund = Assert.Single(after.Ledger, entry => entry.TxId == Keys.StormRefundTxId(orderId));
        Assert.Equal(LedgerType.StormRefund, stormRefund.Type);
        Assert.Equal(Price, stormRefund.AmountCents);
        AssertLedger(after, orderId, LedgerType.Hold, LedgerType.Charge, LedgerType.StormRefund);

        await AssertNoMoneyViolationsAsync();
    }

    [Fact]
    public async Task ChargeAfterFinishUnflownIsNotProcessing()
    {
        var userId = await NewUserAsync(World.InitialBalanceCents);
        var orderId = await NewProcessingOrderAsync(userId);
        Assert.Equal(FinishUnflownOutcome.Ok,
            (await FinishUnflownAsync(Finish(userId, orderId, OrderStatus.Rejected, StopReason.NoSlot))).Outcome);
        var before = await StateAsync(userId);

        var result = await ChargeAsync(userId, orderId, FutureSlot());

        Assert.Equal(ChargeOutcome.NotProcessing, result.Outcome);
        Assert.Equal(before, await StateAsync(userId));

        // Naplata narudžbe koja ne postoji ni ne počinje.
        Assert.Equal(ChargeOutcome.NotProcessing, (await ChargeAsync(userId, NewOrderId(userId), FutureSlot())).Outcome);
        Assert.Equal(before, await StateAsync(userId));

        await AssertNoMoneyViolationsAsync();
    }

    [Fact]
    public async Task FinishUnflownAfterChargeWithoutRefundIsNotAllowed()
    {
        var userId = await NewUserAsync(World.InitialBalanceCents);
        var orderId = await NewProcessingOrderAsync(userId);
        Assert.Equal(ChargeOutcome.Charged, (await ChargeAsync(userId, orderId, FutureSlot())).Outcome);
        var before = await StateAsync(userId);

        foreach (var finish in new[]
                 {
                     Finish(userId, orderId, OrderStatus.Rejected, StopReason.NoSlot),
                     Finish(userId, orderId, OrderStatus.Cancelled, StopReason.UserCancelled),
                 })
        {
            Assert.Equal(FinishUnflownOutcome.NotAllowed, (await FinishUnflownAsync(finish)).Outcome);
            Assert.Equal(before, await StateAsync(userId));
        }

        await AssertNoMoneyViolationsAsync();
    }

    [Fact]
    public async Task StormRefundOutsideFlightIsNotAllowed()
    {
        var userId = await NewUserAsync(World.InitialBalanceCents);

        // Kreirana, u obradi prije naplate i u obradi poslije naplate.
        var created = NewOrderId(userId);
        Assert.Equal(CreateAndHoldOutcome.Held, (await CreateAndHoldAsync(userId, created)).Outcome);
        await AssertStormRefundNotAllowedAsync(userId, created);

        var processing = await NewProcessingOrderAsync(userId);
        await AssertStormRefundNotAllowedAsync(userId, processing);

        Assert.Equal(ChargeOutcome.Charged, (await ChargeAsync(userId, processing, FutureSlot())).Outcome);
        await AssertStormRefundNotAllowedAsync(userId, processing);

        // Isporučena narudžba se više ne vraća.
        Assert.Equal(SetStatusOutcome.Ok, (await SetStatusAsync(userId, processing, OrderStatus.InFlight)).Outcome);
        Assert.Equal(SetStatusOutcome.Ok, (await SetStatusAsync(userId, processing, OrderStatus.Delivered)).Outcome);
        await AssertStormRefundNotAllowedAsync(userId, processing);

        // Narudžba koja ne postoji.
        await AssertStormRefundNotAllowedAsync(userId, NewOrderId(userId));

        await AssertNoMoneyViolationsAsync();
    }

    private async Task AssertStormRefundNotAllowedAsync(string userId, string orderId)
    {
        var before = await StateAsync(userId);
        Assert.Equal(StormRefundOutcome.NotAllowed, (await StormRefundAsync(userId, orderId)).Outcome);
        Assert.Equal(before, await StateAsync(userId));
    }

    // Pozivi su idempotentni (db.md 1), pa se poslije neuspjelog pokušaja smiju ponoviti.

    private async Task<string> NewUserAsync(long cents)
    {
        var userId = Cluster.NewTestUserId();
        var result = await Cluster.RetryAsync(() => OrderService(userId).SeedAccountAsync(userId, cents, CancellationToken.None));
        Assert.Equal(SeedOutcome.Ok, result.Outcome);
        return userId;
    }

    /// <summary>Kreirana narudžba sa blokadom, prevedena u obradu, kao poslije početka koraka 2.</summary>
    private async Task<string> NewProcessingOrderAsync(string userId)
    {
        var orderId = NewOrderId(userId);
        Assert.Equal(CreateAndHoldOutcome.Held, (await CreateAndHoldAsync(userId, orderId)).Outcome);
        Assert.Equal(SetStatusOutcome.Ok, (await SetStatusAsync(userId, orderId, OrderStatus.Processing)).Outcome);
        return orderId;
    }

    private static string NewOrderId(string userId) => Keys.OrderId(userId, Guid.NewGuid().ToString("N"));

    /// <summary>s0 daleko u budućnosti; OrderService ga samo upisuje.</summary>
    private static long FutureSlot() => Cluster.SlotClock().CurrentSlot + 1000;

    private Task<CreateAndHoldResult> CreateAndHoldAsync(string userId, string orderId)
    {
        var request = new CreateOrderRequest
        {
            OrderId = orderId,
            UserId = userId,
            DestX = Destination.X,
            DestY = Destination.Y,
            PriceCents = Price,
            ForceReject = false,
        };
        return Cluster.RetryAsync(() => OrderService(userId).CreateAndHoldAsync(request, CancellationToken.None));
    }

    private Task<SetStatusResult> SetStatusAsync(string userId, string orderId, OrderStatus status) =>
        Cluster.RetryAsync(() => OrderService(userId).SetStatusAsync(userId, orderId, status, CancellationToken.None));

    private Task<ChargeResult> ChargeAsync(string userId, string orderId, long departureSlot) =>
        Cluster.RetryAsync(() => OrderService(userId).ChargeAsync(userId, orderId, departureSlot, CancellationToken.None));

    private Task<RefundChargeResult> RefundChargeAsync(string userId, string orderId) =>
        Cluster.RetryAsync(() => OrderService(userId).RefundChargeAsync(userId, orderId, CancellationToken.None));

    private Task<StormRefundResult> StormRefundAsync(string userId, string orderId) =>
        Cluster.RetryAsync(() => OrderService(userId).StormRefundAsync(userId, orderId, CancellationToken.None));

    private Task<FinishUnflownResult> FinishUnflownAsync(FinishRequest request) =>
        Cluster.RetryAsync(() => OrderService(request.UserId).FinishUnflownAsync(request, CancellationToken.None));

    private static FinishRequest Finish(string userId, string orderId, OrderStatus status, StopReason reason) => new()
    {
        UserId = userId,
        OrderId = orderId,
        DestX = Destination.X,
        DestY = Destination.Y,
        PriceCents = Price,
        Status = status,
        Reason = reason,
        FailedStep = null,
    };

    private IOrderService OrderService(string userId) =>
        _proxies.OrderService<IOrderService>(PartitionKeyHelper.ForAccount(userId));

    private static void AssertAmounts(Order order, long held, long charged, long refunded)
    {
        Assert.Equal(held, order.HeldCents);
        Assert.Equal(charged, order.ChargedCents);
        Assert.Equal(refunded, order.RefundedCents);
    }

    /// <summary>Stavke narudžbe u <c>ledger</c> su tačno zadate vrste, svaka na iznos cijene.</summary>
    private static void AssertLedger(UserState state, string orderId, params LedgerType[] types)
    {
        var entries = state.Ledger.Where(entry => entry.OrderId == orderId).ToArray();
        Assert.Equal(types.OrderBy(type => type), entries.Select(entry => entry.Type).OrderBy(type => type));
        Assert.All(entries, entry => Assert.Equal(Price, entry.AmountCents));
    }

    /// <summary>Račun, narudžbe i stavke u ledger-u korisnika, iz snimka njegove particije.</summary>
    private async Task<UserState> StateAsync(string userId)
    {
        var snapshot = await Cluster.RetryAsync(() => OrderService(userId).GetSnapshotAsync(CancellationToken.None));

        return new UserState(
            Assert.Single(snapshot.Accounts, account => account.UserId == userId),
            snapshot.Orders.Where(order => order.UserId == userId)
                .OrderBy(order => order.OrderId, StringComparer.Ordinal).ToArray(),
            snapshot.Ledger.Where(entry => entry.UserId == userId)
                .OrderBy(entry => entry.TxId, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// Checker nad snimkom svih particija OrderService-a ne prijavljuje kršenje pravila 3. Ostale
    /// kolekcije su prazne, jer ovaj zadatak ne koristi druge servise.
    /// </summary>
    private async Task AssertNoMoneyViolationsAsync()
    {
        using var fabric = Cluster.Connect();
        var partitions = await Cluster.GetInt64PartitionsAsync(fabric, Proxies.OrderServiceUri);

        var accounts = new List<Account>();
        var orders = new List<Order>();
        var ledger = new List<LedgerEntry>();
        foreach (var partition in partitions)
        {
            var snapshot = await Cluster.RetryAsync(() =>
                _proxies.OrderService<IOrderService>(partition.LowKey).GetSnapshotAsync(CancellationToken.None));
            accounts.AddRange(snapshot.Accounts);
            orders.AddRange(snapshot.Orders);
            ledger.AddRange(snapshot.Ledger);
        }

        var result = InvariantChecker.Check(new SystemSnapshot
        {
            Accounts = accounts.ToArray(),
            Orders = orders.ToArray(),
            Ledger = ledger.ToArray(),
            Drones = [],
            Assignments = [],
            Flights = [],
            Slots = [],
            Releases = [],
            Closures = [],
            Sagas = [],
            ActiveSagaCount = 0,
            CurrentSlot = Cluster.SlotClock().CurrentSlot,
        });

        var money = result.Violations.Where(violation => violation.Rule == ViolationRule.Money).ToArray();
        Assert.True(money.Length == 0,
            "Kršenja pravila 3: " + string.Join("; ", money.Select(v => $"{v.Subject}: {v.Details}")));
    }

    private sealed record UserState(Account Account, Order[] Orders, LedgerEntry[] Ledger)
    {
        // Nizovi se porede po sadržaju, ne po referenci.
        public bool Equals(UserState? other) =>
            other is not null
            && Account == other.Account
            && Orders.SequenceEqual(other.Orders)
            && Ledger.SequenceEqual(other.Ledger);

        public override int GetHashCode() => Account.GetHashCode();
    }
}
