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
/// Računi, narudžbe i <c>ledger</c> (db.md 4): SeedAccount, GetSnapshot i čitanje narudžbi
/// (zadatak 3.2), CreateAndHold, SetStatus i FinishUnflown (3.3a) i Charge, RefundCharge i
/// StormRefund (3.3b).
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
        // Bez iznosa i stanja računa.
        _logger.LogInformation("SeedAccount {UserId}: {Outcome}, novi seed: {Created}",
            userId, result.Outcome, created);
        return result;
    }

    public async Task<CreateAndHoldResult> CreateAndHoldAsync(CreateOrderRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.OrderId);
        ArgumentException.ThrowIfNullOrEmpty(request.UserId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.PriceCents);

        var accounts = await StateManager.GetOrAddAsync<IReliableDictionary<string, Account>>(AccountsDictionary);
        var orders = await StateManager.GetOrAddAsync<IReliableDictionary<string, Order>>(OrdersDictionary);
        var ledger = await StateManager.GetOrAddAsync<IReliableDictionary<string, LedgerEntry>>(LedgerDictionary);

        using var tx = StateManager.CreateTransaction();

        // Prvo red narudžbe, pa red računa, oba sa LockMode.Update (db.md 4).
        var existing = await orders.TryGetValueAsync(tx, request.OrderId, LockMode.Update, LockTimeout, cancellationToken);

        CreateAndHoldOutcome outcome;
        if (existing.HasValue)
        {
            // Ponovljen ili zakašnjeli poziv: ishod koji odgovara postojećoj narudžbi, bez izmjene.
            EnsureOwner(existing.Value, request.UserId);
            outcome = OutcomeOf(existing.Value);
        }
        else if (request.ForceReject)
        {
            // Testni otkaz koraka 1: odbijena narudžba sa iznosima 0, račun se ne mijenja (tech.md 9).
            await orders.AddAsync(tx, request.OrderId,
                NewOrder(request, OrderStatus.Rejected, StopReason.TestFailure, Reasons.MinFailStep, heldCents: 0),
                LockTimeout, cancellationToken);
            await tx.CommitAsync();
            outcome = CreateAndHoldOutcome.TestFailure;
        }
        else
        {
            var account = await accounts.TryGetValueAsync(tx, request.UserId, LockMode.Update, LockTimeout, cancellationToken);

            // Korisnik bez računa ima raspoloživo 0 (db.md 4).
            var available = account.HasValue ? account.Value.BalanceCents - account.Value.HeldCents : 0;
            if (available < request.PriceCents)
            {
                await orders.AddAsync(tx, request.OrderId,
                    NewOrder(request, OrderStatus.Rejected, StopReason.InsufficientFunds, failedStep: null, heldCents: 0),
                    LockTimeout, cancellationToken);
                await tx.CommitAsync();
                outcome = CreateAndHoldOutcome.NoFunds;
            }
            else
            {
                var txId = Keys.HoldTxId(request.OrderId);
                var entry = new LedgerEntry
                {
                    TxId = txId,
                    OrderId = request.OrderId,
                    UserId = request.UserId,
                    Type = LedgerType.Hold,
                    AmountCents = request.PriceCents,
                    At = _clock.UtcNow,
                };

                await orders.AddAsync(tx, request.OrderId,
                    NewOrder(request, OrderStatus.Created, reason: null, failedStep: null, heldCents: request.PriceCents),
                    LockTimeout, cancellationToken);
                await accounts.SetAsync(tx, request.UserId,
                    account.Value with { HeldCents = account.Value.HeldCents + request.PriceCents },
                    LockTimeout, cancellationToken);
                await ledger.AddAsync(tx, txId, entry, LockTimeout, cancellationToken);
                await tx.CommitAsync();
                outcome = CreateAndHoldOutcome.Held;
            }
        }

        _logger.LogInformation("CreateAndHold {OrderId}: {Outcome}, ponovljen: {Repeated}",
            request.OrderId, outcome, existing.HasValue);
        return new CreateAndHoldResult { Outcome = outcome };
    }

    public async Task<SetStatusResult> SetStatusAsync(string userId, string orderId, OrderStatus status,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentException.ThrowIfNullOrEmpty(orderId);

        var orders = await StateManager.GetOrAddAsync<IReliableDictionary<string, Order>>(OrdersDictionary);

        using var tx = StateManager.CreateTransaction();

        // Mijenja se samo narudžba, pa se zaključava samo njen red (db.md 4).
        var order = await orders.TryGetValueAsync(tx, orderId, LockMode.Update, LockTimeout, cancellationToken);

        SetStatusOutcome outcome;
        if (!order.HasValue || order.Value.UserId != userId)
        {
            // Tuđa narudžba se ne razlikuje od nepostojeće (db.md 4).
            outcome = SetStatusOutcome.NotFound;
        }
        else if (order.Value.Status == status)
        {
            // Ponovljen poziv ništa ne mijenja.
            outcome = SetStatusOutcome.Ok;
        }
        else if (IsSetStatusTransition(order.Value.Status, status))
        {
            await orders.SetAsync(tx, orderId, order.Value with { Status = status, UpdatedAt = _clock.UtcNow },
                LockTimeout, cancellationToken);
            await tx.CommitAsync();
            outcome = SetStatusOutcome.Ok;
        }
        else
        {
            outcome = SetStatusOutcome.NotAllowed;
        }

        _logger.LogInformation("SetStatus {OrderId} u {Status}: {Outcome}", orderId, status, outcome);
        return new SetStatusResult { Outcome = outcome };
    }

    public async Task<ChargeResult> ChargeAsync(string userId, string orderId, long departureSlot,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentException.ThrowIfNullOrEmpty(orderId);

        var accounts = await StateManager.GetOrAddAsync<IReliableDictionary<string, Account>>(AccountsDictionary);
        var orders = await StateManager.GetOrAddAsync<IReliableDictionary<string, Order>>(OrdersDictionary);
        var ledger = await StateManager.GetOrAddAsync<IReliableDictionary<string, LedgerEntry>>(LedgerDictionary);
        var txId = Keys.ChargeTxId(orderId);

        using var tx = StateManager.CreateTransaction();

        // Prvo red narudžbe, pa red računa, oba sa LockMode.Update (db.md 4). Zaključan red narudžbe
        // čini da istovremene naplate iste narudžbe idu jedna za drugom.
        var order = await orders.TryGetValueAsync(tx, orderId, LockMode.Update, LockTimeout, cancellationToken);
        if (order.HasValue)
            EnsureOwner(order.Value, userId);

        ChargeOutcome outcome;
        var repeated = order.HasValue && (await ledger.TryGetValueAsync(tx, txId, LockTimeout, cancellationToken)).HasValue;
        if (repeated)
        {
            // Stavka Charge već postoji: raniji ishod, bez druge naplate (db.md 4).
            outcome = ChargeOutcome.Charged;
        }
        else if (!order.HasValue
                 || order.Value.Status != OrderStatus.Processing
                 || order.Value.HeldCents != order.Value.PriceCents)
        {
            // Zakašnjeli Charge poslije kompenzacije ne prolazi, jer narudžba više nije u obradi.
            outcome = ChargeOutcome.NotProcessing;
        }
        else
        {
            var price = order.Value.PriceCents;
            var account = await LockAccountAsync(accounts, tx, order.Value, cancellationToken);
            var now = _clock.UtcNow;

            await accounts.SetAsync(tx, userId, account with
            {
                BalanceCents = account.BalanceCents - price,
                HeldCents = account.HeldCents - price,
            }, LockTimeout, cancellationToken);
            await orders.SetAsync(tx, orderId, order.Value with
            {
                HeldCents = 0,
                ChargedCents = price,
                DepartureSlot = departureSlot,
                UpdatedAt = now,
            }, LockTimeout, cancellationToken);
            await ledger.AddAsync(tx, txId, NewEntry(txId, order.Value, LedgerType.Charge, now),
                LockTimeout, cancellationToken);
            await tx.CommitAsync();
            outcome = ChargeOutcome.Charged;
        }

        _logger.LogInformation("Charge {OrderId} za slot {DepartureSlot}: {Outcome}, ponovljen: {Repeated}",
            orderId, departureSlot, outcome, repeated);
        return new ChargeResult { Outcome = outcome };
    }

    public async Task<RefundChargeResult> RefundChargeAsync(string userId, string orderId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentException.ThrowIfNullOrEmpty(orderId);

        var accounts = await StateManager.GetOrAddAsync<IReliableDictionary<string, Account>>(AccountsDictionary);
        var orders = await StateManager.GetOrAddAsync<IReliableDictionary<string, Order>>(OrdersDictionary);
        var ledger = await StateManager.GetOrAddAsync<IReliableDictionary<string, LedgerEntry>>(LedgerDictionary);
        var txId = Keys.RefundTxId(orderId);

        using var tx = StateManager.CreateTransaction();

        // Prvo red narudžbe, pa red računa, oba sa LockMode.Update (db.md 4).
        var order = await orders.TryGetValueAsync(tx, orderId, LockMode.Update, LockTimeout, cancellationToken);
        if (order.HasValue)
            EnsureOwner(order.Value, userId);

        RefundChargeOutcome outcome;
        var repeated = order.HasValue && (await ledger.TryGetValueAsync(tx, txId, LockTimeout, cancellationToken)).HasValue;
        if (repeated)
        {
            // Stavka Refund već postoji, i kada je narudžba u međuvremenu završena (db.md 4).
            outcome = RefundChargeOutcome.Ok;
        }
        else if (!order.HasValue
                 || order.Value.Status != OrderStatus.Processing
                 || order.Value.ChargedCents != order.Value.PriceCents
                 || order.Value.RefundedCents != 0)
        {
            outcome = RefundChargeOutcome.NotAllowed;
        }
        else
        {
            var price = order.Value.PriceCents;
            var account = await LockAccountAsync(accounts, tx, order.Value, cancellationToken);
            var now = _clock.UtcNow;

            // Povrat ne mijenja stanje narudžbe; konačno stanje upisuje FinishUnflown (db.md 4).
            await accounts.SetAsync(tx, userId, account with { BalanceCents = account.BalanceCents + price },
                LockTimeout, cancellationToken);
            await orders.SetAsync(tx, orderId, order.Value with { RefundedCents = price, UpdatedAt = now },
                LockTimeout, cancellationToken);
            await ledger.AddAsync(tx, txId, NewEntry(txId, order.Value, LedgerType.Refund, now),
                LockTimeout, cancellationToken);
            await tx.CommitAsync();
            outcome = RefundChargeOutcome.Ok;
        }

        _logger.LogInformation("RefundCharge {OrderId}: {Outcome}, ponovljen: {Repeated}", orderId, outcome, repeated);
        return new RefundChargeResult { Outcome = outcome };
    }

    public async Task<StormRefundResult> StormRefundAsync(string userId, string orderId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentException.ThrowIfNullOrEmpty(orderId);

        var accounts = await StateManager.GetOrAddAsync<IReliableDictionary<string, Account>>(AccountsDictionary);
        var orders = await StateManager.GetOrAddAsync<IReliableDictionary<string, Order>>(OrdersDictionary);
        var ledger = await StateManager.GetOrAddAsync<IReliableDictionary<string, LedgerEntry>>(LedgerDictionary);

        using var tx = StateManager.CreateTransaction();

        // Prvo red narudžbe, pa red računa, oba sa LockMode.Update (db.md 4).
        var order = await orders.TryGetValueAsync(tx, orderId, LockMode.Update, LockTimeout, cancellationToken);
        if (order.HasValue)
            EnsureOwner(order.Value, userId);

        StormRefundOutcome outcome;
        var repeated = order.HasValue && order.Value.Status == OrderStatus.Refunded;
        if (repeated)
        {
            // Narudžba je već vraćena (db.md 4).
            outcome = StormRefundOutcome.Ok;
        }
        else if (!order.HasValue
                 || order.Value.Status != OrderStatus.InFlight
                 || order.Value.ChargedCents != order.Value.PriceCents
                 || order.Value.RefundedCents != 0)
        {
            // Naplata koja je već vraćena sa RefundCharge ne vraća se još jednom (db.md 4).
            outcome = StormRefundOutcome.NotAllowed;
        }
        else
        {
            var price = order.Value.PriceCents;
            var account = await LockAccountAsync(accounts, tx, order.Value, cancellationToken);
            var txId = Keys.StormRefundTxId(orderId);
            var now = _clock.UtcNow;

            await accounts.SetAsync(tx, userId, account with { BalanceCents = account.BalanceCents + price },
                LockTimeout, cancellationToken);
            await orders.SetAsync(tx, orderId, order.Value with
            {
                Status = OrderStatus.Refunded,
                Reason = StopReason.Storm,
                FailedStep = null,
                RefundedCents = price,
                UpdatedAt = now,
            }, LockTimeout, cancellationToken);
            await ledger.AddAsync(tx, txId, NewEntry(txId, order.Value, LedgerType.StormRefund, now),
                LockTimeout, cancellationToken);
            await tx.CommitAsync();
            outcome = StormRefundOutcome.Ok;
        }

        _logger.LogInformation("StormRefund {OrderId}: {Outcome}, ponovljen: {Repeated}", orderId, outcome, repeated);
        return new StormRefundResult { Outcome = outcome };
    }

    /// <summary>
    /// Zaključava red računa vlasnika narudžbe, poslije reda narudžbe (db.md 4). Narudžba sa novcem
    /// bez računa znači oštećeno stanje.
    /// </summary>
    private async Task<Account> LockAccountAsync(IReliableDictionary<string, Account> accounts, ITransaction tx,
        Order order, CancellationToken cancellationToken)
    {
        var account = await accounts.TryGetValueAsync(tx, order.UserId, LockMode.Update, LockTimeout, cancellationToken);
        return account.HasValue
            ? account.Value
            : throw new InvalidOperationException($"Narudžba {order.OrderId} ima novac, a račun ne postoji.");
    }

    /// <summary>Stavka u <c>ledger</c> za narudžbu, na iznos njene cijene (db.md 4).</summary>
    private static LedgerEntry NewEntry(string txId, Order order, LedgerType type, DateTime at) => new()
    {
        TxId = txId,
        OrderId = order.OrderId,
        UserId = order.UserId,
        Type = type,
        AmountCents = order.PriceCents,
        At = at,
    };

    public async Task<FinishUnflownResult> FinishUnflownAsync(FinishRequest request, CancellationToken cancellationToken)
    {
        ValidateFinishRequest(request);

        var accounts = await StateManager.GetOrAddAsync<IReliableDictionary<string, Account>>(AccountsDictionary);
        var orders = await StateManager.GetOrAddAsync<IReliableDictionary<string, Order>>(OrdersDictionary);
        var ledger = await StateManager.GetOrAddAsync<IReliableDictionary<string, LedgerEntry>>(LedgerDictionary);

        using var tx = StateManager.CreateTransaction();

        // Prvo red narudžbe, pa red računa, oba sa LockMode.Update (db.md 4). Zaključava se i ključ
        // narudžbe koja još ne postoji, pa zakašnjeli CreateAndHold čeka ovu transakciju.
        var existing = await orders.TryGetValueAsync(tx, request.OrderId, LockMode.Update, LockTimeout, cancellationToken);

        FinishUnflownOutcome outcome;
        if (!existing.HasValue)
        {
            // Saga je završena prije koraka 1: narudžba se upisuje odmah u konačnom stanju, sa
            // iznosima 0, da zakašnjeli CreateAndHold vrati AlreadyFinished (db.md 4).
            var now = _clock.UtcNow;
            await orders.AddAsync(tx, request.OrderId, new Order
            {
                OrderId = request.OrderId,
                UserId = request.UserId,
                DestX = request.DestX,
                DestY = request.DestY,
                PriceCents = request.PriceCents,
                Status = request.Status,
                Reason = request.Reason,
                FailedStep = request.FailedStep,
                HeldCents = 0,
                ChargedCents = 0,
                RefundedCents = 0,
                DepartureSlot = null,
                CreatedAt = now,
                UpdatedAt = now,
            }, LockTimeout, cancellationToken);
            await tx.CommitAsync();
            outcome = FinishUnflownOutcome.Ok;
        }
        else
        {
            var order = existing.Value;
            EnsureOwner(order, request.UserId);

            if (order.Status == request.Status)
            {
                // Ponovljen poziv: isto konačno stanje.
                outcome = FinishUnflownOutcome.Ok;
            }
            else if (order.Status is not (OrderStatus.Created or OrderStatus.Processing)
                     || !OrderTransitions.IsAllowed(order.Status, request.Status)
                     || (order.ChargedCents > 0 && order.RefundedCents == 0))
            {
                // Narudžba je poletjela ili završena, prelaz nije u prd.md 5.2, ili naplata nije
                // vraćena, pa novac ne smije tiho nestati (db.md 4).
                outcome = FinishUnflownOutcome.NotAllowed;
            }
            else
            {
                var finished = order with
                {
                    Status = request.Status,
                    Reason = request.Reason,
                    FailedStep = request.FailedStep,
                    UpdatedAt = _clock.UtcNow,
                };

                if (order.HeldCents > 0)
                {
                    var account = await accounts.TryGetValueAsync(tx, order.UserId, LockMode.Update, LockTimeout,
                        cancellationToken);
                    if (!account.HasValue)
                        throw new InvalidOperationException($"Narudžba {order.OrderId} ima blokadu, a račun ne postoji.");

                    var txId = Keys.ReleaseTxId(order.OrderId);
                    var entry = new LedgerEntry
                    {
                        TxId = txId,
                        OrderId = order.OrderId,
                        UserId = order.UserId,
                        Type = LedgerType.Release,
                        AmountCents = order.HeldCents,
                        At = finished.UpdatedAt,
                    };

                    await accounts.SetAsync(tx, order.UserId,
                        account.Value with { HeldCents = account.Value.HeldCents - order.HeldCents },
                        LockTimeout, cancellationToken);
                    await ledger.AddAsync(tx, txId, entry, LockTimeout, cancellationToken);
                    finished = finished with { HeldCents = 0 };
                }

                await orders.SetAsync(tx, order.OrderId, finished, LockTimeout, cancellationToken);
                await tx.CommitAsync();
                outcome = FinishUnflownOutcome.Ok;
            }
        }

        _logger.LogInformation("FinishUnflown {OrderId} u {Status} ({Reason}): {Outcome}",
            request.OrderId, request.Status, request.Reason, outcome);
        return new FinishUnflownResult { Outcome = outcome };
    }

    /// <summary>
    /// Zahtjev za FinishUnflown traži stanje odbijena ili otkazana, razlog koji to stanje dozvoljava i
    /// korak tačno uz TestFailure. Neispravan zahtjev je greška u pozivu (db.md 4).
    /// </summary>
    private static void ValidateFinishRequest(FinishRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.OrderId);
        ArgumentException.ThrowIfNullOrEmpty(request.UserId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.PriceCents);

        if (request.Status is not (OrderStatus.Rejected or OrderStatus.Cancelled))
            throw new ArgumentException($"FinishUnflown ne vodi u stanje {request.Status}.", nameof(request));

        if (!Reasons.IsAllowed(request.Reason, request.Status))
            throw new ArgumentException($"Razlog {request.Reason} ne dozvoljava stanje {request.Status}.", nameof(request));

        // Reasons.Text baca izuzetak za korak bez TestFailure, ili TestFailure bez koraka od 1 do 4.
        _ = Reasons.Text(request.Reason, request.FailedStep);
    }

    /// <summary>
    /// SetStatus upisuje samo prelaze bez razloga i bez promjene iznosa: kreirana → u obradi,
    /// u obradi → u letu i u letu → isporučena. Odbijenu i otkazanu upisuje FinishUnflown, a vraćenu
    /// StormRefund (db.md 4).
    /// </summary>
    private static bool IsSetStatusTransition(OrderStatus from, OrderStatus to) =>
        to is (OrderStatus.Processing or OrderStatus.InFlight or OrderStatus.Delivered)
        && OrderTransitions.IsAllowed(from, to);

    /// <summary>Ishod CreateAndHold koji odgovara postojećoj narudžbi (db.md 4).</summary>
    private static CreateAndHoldOutcome OutcomeOf(Order order) => order switch
    {
        { Status: OrderStatus.Created or OrderStatus.Processing or OrderStatus.InFlight } => CreateAndHoldOutcome.Held,
        { Status: OrderStatus.Rejected, Reason: StopReason.InsufficientFunds } => CreateAndHoldOutcome.NoFunds,
        { Status: OrderStatus.Rejected, Reason: StopReason.TestFailure, FailedStep: Reasons.MinFailStep } =>
            CreateAndHoldOutcome.TestFailure,
        _ => CreateAndHoldOutcome.AlreadyFinished,
    };

    /// <summary>
    /// orderId se izvodi iz userId-ja, pa narudžba drugog korisnika znači grešku u pozivu (db.md 4).
    /// </summary>
    private static void EnsureOwner(Order order, string userId)
    {
        if (order.UserId != userId)
            throw new InvalidOperationException($"Narudžba {order.OrderId} ne pripada korisniku iz zahtjeva.");
    }

    /// <summary>Nova narudžba iz zahtjeva za korak 1, bez naplate i povrata.</summary>
    private Order NewOrder(CreateOrderRequest request, OrderStatus status, StopReason? reason, int? failedStep,
        long heldCents)
    {
        var now = _clock.UtcNow;
        return new Order
        {
            OrderId = request.OrderId,
            UserId = request.UserId,
            DestX = request.DestX,
            DestY = request.DestY,
            PriceCents = request.PriceCents,
            Status = status,
            Reason = reason,
            FailedStep = failedStep,
            HeldCents = heldCents,
            ChargedCents = 0,
            RefundedCents = 0,
            DepartureSlot = null,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    public async Task<long> GetAvailableCentsAsync(string userId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);

        var accounts = await StateManager.GetOrAddAsync<IReliableDictionary<string, Account>>(AccountsDictionary);

        using var tx = StateManager.CreateTransaction();
        var account = await accounts.TryGetValueAsync(tx, userId, LockTimeout, cancellationToken);

        // Korisnik bez računa ima raspoloživo 0, kao u CreateAndHold (db.md 4).
        return account.HasValue ? account.Value.BalanceCents - account.Value.HeldCents : 0;
    }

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
