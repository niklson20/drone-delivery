using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// CreateAndHold, SetStatus i FinishUnflown u OrderService-u (zadatak 3.3a, db.md 4). Svaki test
/// koristi svoje <c>test-{guid}</c> korisnike i nove orderId-jeve, a na kraju provjerava da checker nad
/// snimkom OrderService-a ne prijavljuje kršenje pravila 3. Prije pokretanja:
/// <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "3.3a")]
public sealed class OrderLifecycleTests
{
    // Odredište iz primjera u db.md 10: d = 3, cijena 390 centi.
    private static readonly Sector Destination = new(4, 3);
    private static readonly long Price = RoutePlanner.Plan(Destination).Plan!.PriceCents;

    private readonly Proxies _proxies = new(Cluster.CallTimeout);

    [Fact]
    public async Task RepeatedCallsHaveSameOutcomeAndEffect()
    {
        var userId = await NewUserAsync(World.InitialBalanceCents);
        var orderId = NewOrderId(userId);

        Assert.Equal(CreateAndHoldOutcome.Held, (await CreateAndHoldAsync(userId, orderId)).Outcome);
        var afterCreate = await StateAsync(userId);
        Assert.Equal(CreateAndHoldOutcome.Held, (await CreateAndHoldAsync(userId, orderId)).Outcome);
        Assert.Equal(afterCreate, await StateAsync(userId));

        Assert.Equal(SetStatusOutcome.Ok, (await SetStatusAsync(userId, orderId, OrderStatus.Processing)).Outcome);
        var afterSetStatus = await StateAsync(userId);
        Assert.Equal(SetStatusOutcome.Ok, (await SetStatusAsync(userId, orderId, OrderStatus.Processing)).Outcome);
        Assert.Equal(afterSetStatus, await StateAsync(userId));

        var finish = Finish(userId, orderId, OrderStatus.Rejected, StopReason.NoDrone);
        Assert.Equal(FinishUnflownOutcome.Ok, (await FinishUnflownAsync(finish)).Outcome);
        var afterFinish = await StateAsync(userId);
        Assert.Equal(FinishUnflownOutcome.Ok, (await FinishUnflownAsync(finish)).Outcome);
        Assert.Equal(afterFinish, await StateAsync(userId));

        // Zakašnjeli CreateAndHold poslije završetka ne mijenja ništa.
        Assert.Equal(CreateAndHoldOutcome.AlreadyFinished, (await CreateAndHoldAsync(userId, orderId)).Outcome);
        Assert.Equal(afterFinish, await StateAsync(userId));

        await AssertNoMoneyViolationsAsync();
    }

    [Fact]
    public async Task RejectedCreateAndHoldIsRepeatedWithSameOutcome()
    {
        var poorUser = await NewUserAsync(World.User0InitialBalanceCents);
        var poorOrder = NewOrderId(poorUser);
        Assert.Equal(CreateAndHoldOutcome.NoFunds, (await CreateAndHoldAsync(poorUser, poorOrder)).Outcome);
        var afterNoFunds = await StateAsync(poorUser);
        Assert.Equal(CreateAndHoldOutcome.NoFunds, (await CreateAndHoldAsync(poorUser, poorOrder)).Outcome);
        Assert.Equal(afterNoFunds, await StateAsync(poorUser));

        var userId = await NewUserAsync(World.InitialBalanceCents);
        var orderId = NewOrderId(userId);
        Assert.Equal(CreateAndHoldOutcome.TestFailure, (await CreateAndHoldAsync(userId, orderId, forceReject: true)).Outcome);
        var afterTestFailure = await StateAsync(userId);
        Assert.Equal(CreateAndHoldOutcome.TestFailure, (await CreateAndHoldAsync(userId, orderId, forceReject: true)).Outcome);
        // I bez ForceReject ponovljen poziv vraća ishod postojeće narudžbe.
        Assert.Equal(CreateAndHoldOutcome.TestFailure, (await CreateAndHoldAsync(userId, orderId)).Outcome);
        Assert.Equal(afterTestFailure, await StateAsync(userId));

        await AssertNoMoneyViolationsAsync();
    }

    [Fact]
    public async Task UserWithOneEuroGetsNoFunds()
    {
        var userId = await NewUserAsync(World.User0InitialBalanceCents);
        var orderId = NewOrderId(userId);
        var before = await StateAsync(userId);

        var result = await CreateAndHoldAsync(userId, orderId);

        Assert.Equal(CreateAndHoldOutcome.NoFunds, result.Outcome);
        var after = await StateAsync(userId);
        Assert.Equal(before.Account, after.Account);
        Assert.Equal(before.Ledger, after.Ledger);

        var order = Assert.Single(after.Orders);
        Assert.Equal(OrderStatus.Rejected, order.Status);
        Assert.Equal(StopReason.InsufficientFunds, order.Reason);
        Assert.Null(order.FailedStep);
        AssertAmounts(order, 0, 0, 0);

        await AssertNoMoneyViolationsAsync();
    }

    [Fact]
    public async Task ForceRejectGivesRejectedOrderWithTestFailureAtStep1()
    {
        var userId = await NewUserAsync(World.InitialBalanceCents);
        var orderId = NewOrderId(userId);
        var before = await StateAsync(userId);

        var result = await CreateAndHoldAsync(userId, orderId, forceReject: true);

        Assert.Equal(CreateAndHoldOutcome.TestFailure, result.Outcome);
        var after = await StateAsync(userId);
        Assert.Equal(before.Account, after.Account);
        Assert.Equal(before.Ledger, after.Ledger);

        var order = Assert.Single(after.Orders);
        Assert.Equal(OrderStatus.Rejected, order.Status);
        Assert.Equal(StopReason.TestFailure, order.Reason);
        Assert.Equal(1, order.FailedStep);
        AssertAmounts(order, 0, 0, 0);

        await AssertNoMoneyViolationsAsync();
    }

    [Fact]
    public async Task SetStatusOutsideTransitionsIsNotAllowed()
    {
        var userId = await NewUserAsync(World.InitialBalanceCents);
        var orderId = NewOrderId(userId);
        Assert.Equal(CreateAndHoldOutcome.Held, (await CreateAndHoldAsync(userId, orderId)).Outcome);
        var before = await StateAsync(userId);

        // Iz kreirane SetStatus vodi samo u obradu. Prelaz u otkazanu postoji u prd.md 5.2, ali ga
        // upisuje FinishUnflown, sa razlogom i oslobađanjem blokade (db.md 4).
        foreach (var status in new[]
                 {
                     OrderStatus.InFlight, OrderStatus.Delivered, OrderStatus.Rejected, OrderStatus.Cancelled,
                     OrderStatus.Refunded,
                 })
        {
            Assert.Equal(SetStatusOutcome.NotAllowed, (await SetStatusAsync(userId, orderId, status)).Outcome);
            Assert.Equal(before, await StateAsync(userId));
        }

        // Nepostojeća narudžba.
        Assert.Equal(SetStatusOutcome.NotFound,
            (await SetStatusAsync(userId, NewOrderId(userId), OrderStatus.Processing)).Outcome);
        Assert.Equal(before, await StateAsync(userId));

        // Iz obrade SetStatus vodi samo u let. Odbijenu i otkazanu upisuje FinishUnflown, a vraćenu
        // StormRefund (db.md 4).
        Assert.Equal(SetStatusOutcome.Ok, (await SetStatusAsync(userId, orderId, OrderStatus.Processing)).Outcome);
        var processing = await StateAsync(userId);
        foreach (var status in new[] { OrderStatus.Rejected, OrderStatus.Cancelled, OrderStatus.Refunded })
        {
            Assert.Equal(SetStatusOutcome.NotAllowed, (await SetStatusAsync(userId, orderId, status)).Outcome);
            Assert.Equal(processing, await StateAsync(userId));
        }

        await AssertNoMoneyViolationsAsync();
    }

    [Fact]
    public async Task FinishUnflownAfterProcessingReleasesHold()
    {
        var userId = await NewUserAsync(World.InitialBalanceCents);
        var orderId = NewOrderId(userId);

        Assert.Equal(CreateAndHoldOutcome.Held, (await CreateAndHoldAsync(userId, orderId)).Outcome);
        var created = await StateAsync(userId);
        Assert.Equal(Price, created.Account.HeldCents);
        AssertAmounts(Assert.Single(created.Orders), Price, 0, 0);

        Assert.Equal(SetStatusOutcome.Ok, (await SetStatusAsync(userId, orderId, OrderStatus.Processing)).Outcome);
        Assert.Equal(FinishUnflownOutcome.Ok,
            (await FinishUnflownAsync(Finish(userId, orderId, OrderStatus.Rejected, StopReason.NoDrone))).Outcome);

        var after = await StateAsync(userId);
        Assert.Equal(World.InitialBalanceCents, after.Account.BalanceCents);
        Assert.Equal(0, after.Account.HeldCents);

        var order = Assert.Single(after.Orders);
        Assert.Equal(OrderStatus.Rejected, order.Status);
        Assert.Equal(StopReason.NoDrone, order.Reason);
        AssertAmounts(order, 0, 0, 0);

        var hold = Assert.Single(after.Ledger, entry => entry.TxId == Keys.HoldTxId(orderId));
        var release = Assert.Single(after.Ledger, entry => entry.TxId == Keys.ReleaseTxId(orderId));
        Assert.Equal(LedgerType.Hold, hold.Type);
        Assert.Equal(LedgerType.Release, release.Type);
        Assert.Equal(Price, hold.AmountCents);
        Assert.Equal(Price, release.AmountCents);

        await AssertNoMoneyViolationsAsync();
    }

    [Fact]
    public async Task FinishUnflownFromCreatedToRejectedIsNotAllowed()
    {
        var userId = await NewUserAsync(World.InitialBalanceCents);
        var orderId = NewOrderId(userId);
        Assert.Equal(CreateAndHoldOutcome.Held, (await CreateAndHoldAsync(userId, orderId)).Outcome);
        var before = await StateAsync(userId);

        var result = await FinishUnflownAsync(Finish(userId, orderId, OrderStatus.Rejected, StopReason.NoDrone));

        Assert.Equal(FinishUnflownOutcome.NotAllowed, result.Outcome);
        Assert.Equal(before, await StateAsync(userId));

        // Iz kreirane u otkazanu prelaz postoji, pa se blokada oslobađa.
        Assert.Equal(FinishUnflownOutcome.Ok,
            (await FinishUnflownAsync(Finish(userId, orderId, OrderStatus.Cancelled, StopReason.UserCancelled))).Outcome);
        var after = await StateAsync(userId);
        Assert.Equal(0, after.Account.HeldCents);
        AssertAmounts(Assert.Single(after.Orders), 0, 0, 0);

        await AssertNoMoneyViolationsAsync();
    }

    [Fact]
    public async Task LateCreateAndHoldAfterFinishUnflownIsAlreadyFinished()
    {
        var userId = await NewUserAsync(World.InitialBalanceCents);
        var orderId = NewOrderId(userId);

        Assert.Equal(FinishUnflownOutcome.Ok,
            (await FinishUnflownAsync(Finish(userId, orderId, OrderStatus.Cancelled, StopReason.UserCancelled))).Outcome);
        var finished = await StateAsync(userId);

        var order = Assert.Single(finished.Orders);
        Assert.Equal(OrderStatus.Cancelled, order.Status);
        Assert.Equal(StopReason.UserCancelled, order.Reason);
        AssertAmounts(order, 0, 0, 0);

        var result = await CreateAndHoldAsync(userId, orderId);

        Assert.Equal(CreateAndHoldOutcome.AlreadyFinished, result.Outcome);
        var after = await StateAsync(userId);
        Assert.Equal(0, after.Account.HeldCents);
        Assert.Equal(finished, after);
        Assert.DoesNotContain(after.Ledger, entry => entry.TxId == Keys.HoldTxId(orderId));

        await AssertNoMoneyViolationsAsync();
    }

    [Fact]
    public async Task GetOrderWithOtherUserReturnsNull()
    {
        var userId = await NewUserAsync(World.InitialBalanceCents);
        var orderId = NewOrderId(userId);
        Assert.Equal(CreateAndHoldOutcome.Held, (await CreateAndHoldAsync(userId, orderId)).Outcome);

        var queries = _proxies.OrderService<IOrderQueries>(PartitionKeyHelper.ForAccount(userId));
        var own = await Cluster.RetryAsync(() => queries.GetOrderAsync(userId, orderId, CancellationToken.None));
        var foreign = await Cluster.RetryAsync(() =>
            queries.GetOrderAsync(Cluster.NewTestUserId(), orderId, CancellationToken.None));

        Assert.NotNull(own);
        Assert.Equal(OrderStatus.Created, own.Status);
        Assert.Null(foreign);

        await AssertNoMoneyViolationsAsync();
    }

    // Pozivi su idempotentni (db.md 1), pa se poslije neuspjelog pokušaja smiju ponoviti.

    private async Task<string> NewUserAsync(long cents)
    {
        var userId = Cluster.NewTestUserId();
        var result = await Cluster.RetryAsync(() => OrderService(userId).SeedAccountAsync(userId, cents, CancellationToken.None));
        Assert.Equal(SeedOutcome.Ok, result.Outcome);
        return userId;
    }

    private static string NewOrderId(string userId) => Keys.OrderId(userId, Guid.NewGuid().ToString("N"));

    private Task<CreateAndHoldResult> CreateAndHoldAsync(string userId, string orderId, bool forceReject = false)
    {
        var request = new CreateOrderRequest
        {
            OrderId = orderId,
            UserId = userId,
            DestX = Destination.X,
            DestY = Destination.Y,
            PriceCents = Price,
            ForceReject = forceReject,
        };
        return Cluster.RetryAsync(() => OrderService(userId).CreateAndHoldAsync(request, CancellationToken.None));
    }

    private Task<SetStatusResult> SetStatusAsync(string userId, string orderId, OrderStatus status) =>
        Cluster.RetryAsync(() => OrderService(userId).SetStatusAsync(userId, orderId, status, CancellationToken.None));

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
