using System.Fabric;
using Contracts;
using Domain;
using Microsoft.Extensions.Logging;
using Microsoft.ServiceFabric.Data;
using Microsoft.ServiceFabric.Data.Collections;
using Microsoft.ServiceFabric.Services.Communication.Runtime;
using Microsoft.ServiceFabric.Services.Remoting.V2.FabricTransport.Runtime;
using Microsoft.ServiceFabric.Services.Runtime;

namespace OrderService;

/// <summary>
/// Računi, narudžbe i <c>ledger</c> (db.md 4). Za sada SeedAccount, GetSnapshot i čitanje narudžbi
/// (zadatak 3.2); CreateAndHold, SetStatus i FinishUnflown dolaze u 3.3a, a Charge, RefundCharge i
/// StormRefund u 3.3b.
/// </summary>
internal sealed class OrderService : StatefulService, IOrderService, IOrderQueries
{
    private const string AccountsDictionary = "accounts";
    private const string OrdersDictionary = "orders";
    private const string LedgerDictionary = "ledger";

    // Čekanje na zaključan red traje najviše 2 s (tech.md 4).
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    private readonly ISlotClock _clock;
    private readonly ILogger _logger;

    public OrderService(StatefulServiceContext context, ISlotClock clock, ILogger logger)
        : base(context)
    {
        _clock = clock;
        _logger = logger;
    }

    // Jedan listener za IOrderService i IOrderQueries (tech.md 4).
    // Bez listenOnSecondary: čita se samo sa primarne replike (tech.md 4, db.md 1).
    protected override IEnumerable<ServiceReplicaListener> CreateServiceReplicaListeners() => new[]
    {
        new ServiceReplicaListener(ctx => new FabricTransportServiceRemotingListener(ctx, this))
    };

    public async Task<SeedResult> SeedAccountAsync(string userId, long cents, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        // Iznos stavke u ledger-u je uvijek pozitivan (db.md 4).
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cents);

        var accounts = await StateManager.GetOrAddAsync<IReliableDictionary<string, Account>>(AccountsDictionary);
        var ledger = await StateManager.GetOrAddAsync<IReliableDictionary<string, LedgerEntry>>(LedgerDictionary);
        var txId = Keys.SeedTxId(userId);

        using var tx = StateManager.CreateTransaction();

        // Seed nema narudžbu, pa se zaključava samo red računa (db.md 4). Dva istovremena seed-a
        // istog korisnika tako čekaju jedan drugog, a drugi nalazi stavku koju je upisao prvi.
        var account = await accounts.TryGetValueAsync(tx, userId, LockMode.Update, LockTimeout, cancellationToken);
        var seed = await ledger.TryGetValueAsync(tx, txId, LockTimeout, cancellationToken);

        // Ponovljen seed ne dodaje novac, jer txId već postoji (db.md 12).
        var created = !seed.HasValue;
        if (created)
        {
            var seeded = account.HasValue
                ? account.Value with { BalanceCents = account.Value.BalanceCents + cents }
                : new Account { UserId = userId, BalanceCents = cents, HeldCents = 0 };
            var entry = new LedgerEntry
            {
                TxId = txId,
                OrderId = null,
                UserId = userId,
                Type = LedgerType.Seed,
                AmountCents = cents,
                At = _clock.UtcNow,
            };

            await accounts.SetAsync(tx, userId, seeded, LockTimeout, cancellationToken);
            await ledger.AddAsync(tx, txId, entry, LockTimeout, cancellationToken);
            await tx.CommitAsync();
        }

        var result = new SeedResult { Outcome = SeedOutcome.Ok };
        // Bez iznosa i stanja računa (CLAUDE.md, Logovi).
        _logger.LogInformation("SeedAccount {UserId}: {Outcome}, novi seed: {Created}",
            userId, result.Outcome, created);
        return result;
    }

    public Task<CreateAndHoldResult> CreateAndHoldAsync(CreateOrderRequest request, CancellationToken cancellationToken) =>
        throw new NotImplementedException("CreateAndHold dolazi u zadatku 3.3a.");

    public Task<SetStatusResult> SetStatusAsync(string userId, string orderId, OrderStatus status,
        CancellationToken cancellationToken) =>
        throw new NotImplementedException("SetStatus dolazi u zadatku 3.3a.");

    public Task<ChargeResult> ChargeAsync(string userId, string orderId, long departureSlot,
        CancellationToken cancellationToken) =>
        throw new NotImplementedException("Charge dolazi u zadatku 3.3b.");

    public Task<RefundChargeResult> RefundChargeAsync(string userId, string orderId, CancellationToken cancellationToken) =>
        throw new NotImplementedException("RefundCharge dolazi u zadatku 3.3b.");

    public Task<StormRefundResult> StormRefundAsync(string userId, string orderId, CancellationToken cancellationToken) =>
        throw new NotImplementedException("StormRefund dolazi u zadatku 3.3b.");

    public Task<FinishUnflownResult> FinishUnflownAsync(FinishRequest request, CancellationToken cancellationToken) =>
        throw new NotImplementedException("FinishUnflown dolazi u zadatku 3.3a.");

    public async Task<OrderServiceSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var accounts = await StateManager.GetOrAddAsync<IReliableDictionary<string, Account>>(AccountsDictionary);
        var orders = await StateManager.GetOrAddAsync<IReliableDictionary<string, Order>>(OrdersDictionary);
        var ledger = await StateManager.GetOrAddAsync<IReliableDictionary<string, LedgerEntry>>(LedgerDictionary);

        using var tx = StateManager.CreateTransaction();
        return new OrderServiceSnapshot
        {
            Accounts = await ReadAllAsync(accounts, tx, _ => true, cancellationToken),
            Orders = await ReadAllAsync(orders, tx, _ => true, cancellationToken),
            Ledger = await ReadAllAsync(ledger, tx, _ => true, cancellationToken),
        };
    }

    public async Task<OrderView?> GetOrderAsync(string userId, string orderId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentException.ThrowIfNullOrEmpty(orderId);

        var orders = await StateManager.GetOrAddAsync<IReliableDictionary<string, Order>>(OrdersDictionary);

        using var tx = StateManager.CreateTransaction();
        var order = await orders.TryGetValueAsync(tx, orderId, LockTimeout, cancellationToken);

        // Tuđa narudžba se ne razlikuje od nepostojeće (tech.md 3).
        return order.HasValue && order.Value.UserId == userId ? ToView(order.Value) : null;
    }

    public async Task<OrderView[]> ListOrdersAsync(string userId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);

        var orders = await StateManager.GetOrAddAsync<IReliableDictionary<string, Order>>(OrdersDictionary);

        // Narudžbe korisnika se dobijaju filtriranjem particije po UserId, bez indeksa (db.md 4).
        using var tx = StateManager.CreateTransaction();
        var own = await ReadAllAsync(orders, tx, order => order.UserId == userId, cancellationToken);

        return own
            .OrderByDescending(order => order.CreatedAt)
            .ThenBy(order => order.OrderId, StringComparer.Ordinal)
            .Select(ToView)
            .ToArray();
    }

    /// <summary>Prikaz narudžbe za čitanje; bez stanja računa (tech.md 4).</summary>
    private OrderView ToView(Order order) => new()
    {
        OrderId = order.OrderId,
        X = order.DestX,
        Y = order.DestY,
        PriceCents = order.PriceCents,
        Status = order.Status,
        StatusText = Reasons.StatusText(order.Status),
        Reason = order.Reason,
        ReasonText = order.Reason is { } reason ? Reasons.Text(reason, order.FailedStep) : null,
        DepartureSlot = order.DepartureSlot,
        ExpectedDeliveryAt = order.DepartureSlot is { } departureSlot
            ? FlightMath.ExpectedDeliveryAt(_clock, departureSlot, DistanceOf(order))
            : null,
        CreatedAt = order.CreatedAt,
    };

    /// <summary>
    /// d rute do odredišta narudžbe. Narudžba se upisuje samo za ispravno odredište (tech.md 3),
    /// pa greška ovdje znači oštećen zapis.
    /// </summary>
    private static int DistanceOf(Order order)
    {
        var route = RoutePlanner.Plan(new Sector(order.DestX, order.DestY));
        return route.Plan?.Distance
               ?? throw new InvalidOperationException(
                   $"Narudžba {order.OrderId} ima odredište bez rute: {route.Error}.");
    }

    /// <summary>Redovi kolekcije koji zadovoljavaju uslov.</summary>
    private static async Task<T[]> ReadAllAsync<T>(IReliableDictionary<string, T> dictionary, ITransaction tx,
        Func<T, bool> include, CancellationToken cancellationToken)
    {
        var rows = new List<T>();
        var enumerable = await dictionary.CreateEnumerableAsync(tx);
        using var enumerator = enumerable.GetAsyncEnumerator();
        while (await enumerator.MoveNextAsync(cancellationToken))
        {
            if (include(enumerator.Current.Value))
                rows.Add(enumerator.Current.Value);
        }

        return rows.ToArray();
    }
}
