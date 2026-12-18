using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Istovremene naplate iste narudžbe (zadatak 3.4, db.md 4). Zaključan red narudžbe čini da
/// naplate idu jedna za drugom, pa samo prva upisuje stavku Charge, a ostale je nalaze.
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "3.4")]
public sealed class OrderConcurrentChargeTests
{
    private const int ConcurrentCharges = 20;

    // Odredište iz primjera u db.md 10: d = 3, cijena 390 centi.
    private static readonly Sector Destination = new(4, 3);
    private static readonly long Price = RoutePlanner.Plan(Destination).Plan!.PriceCents;

    private readonly Proxies _proxies = new(Cluster.CallTimeout);

    [Fact]
    public async Task ConcurrentChargesChargeOnce()
    {
        var userId = Cluster.NewTestUserId();
        var seed = await Cluster.RetryAsync(() =>
            OrderService(userId).SeedAccountAsync(userId, World.InitialBalanceCents, CancellationToken.None));
        Assert.Equal(SeedOutcome.Ok, seed.Outcome);

        var orderId = Keys.OrderId(userId, Guid.NewGuid().ToString("N"));
        var request = new CreateOrderRequest
        {
            OrderId = orderId,
            UserId = userId,
            DestX = Destination.X,
            DestY = Destination.Y,
            PriceCents = Price,
            ForceReject = false,
        };
        var created = await Cluster.RetryAsync(() =>
            OrderService(userId).CreateAndHoldAsync(request, CancellationToken.None));
        Assert.Equal(CreateAndHoldOutcome.Held, created.Outcome);
        var processing = await Cluster.RetryAsync(() =>
            OrderService(userId).SetStatusAsync(userId, orderId, OrderStatus.Processing, CancellationToken.None));
        Assert.Equal(SetStatusOutcome.Ok, processing.Outcome);

        var before = await AccountAsync(userId);
        var departureSlot = Cluster.SlotClock().CurrentSlot + 1000;

        // Svi pozivi kreću odjednom. Charge je idempotentan (db.md 1), pa se poziv koji ne uspije
        // zbog isteka zaključavanja smije ponoviti.
        var results = await Task.WhenAll(Enumerable.Range(0, ConcurrentCharges).Select(_ => Task.Run(() =>
            Cluster.RetryAsync(() =>
                OrderService(userId).ChargeAsync(userId, orderId, departureSlot, CancellationToken.None)))));

        Assert.All(results, result => Assert.Equal(ChargeOutcome.Charged, result.Outcome));

        var snapshot = await Cluster.RetryAsync(() => OrderService(userId).GetSnapshotAsync(CancellationToken.None));

        var charge = Assert.Single(snapshot.Ledger,
            entry => entry.OrderId == orderId && entry.Type == LedgerType.Charge);
        Assert.Equal(Keys.ChargeTxId(orderId), charge.TxId);
        Assert.Equal(Price, charge.AmountCents);

        var after = Assert.Single(snapshot.Accounts, account => account.UserId == userId);
        Assert.Equal(before.BalanceCents - Price, after.BalanceCents);
        Assert.Equal(before.HeldCents - Price, after.HeldCents);
    }

    private async Task<Account> AccountAsync(string userId)
    {
        var snapshot = await Cluster.RetryAsync(() => OrderService(userId).GetSnapshotAsync(CancellationToken.None));
        return Assert.Single(snapshot.Accounts, account => account.UserId == userId);
    }

    private IOrderService OrderService(string userId) =>
        _proxies.OrderService<IOrderService>(PartitionKeyHelper.ForAccount(userId));
}
