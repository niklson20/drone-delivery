using Domain;

namespace Tests;

/// <summary>
/// Pravi ispravne snimke (db.md 11) za tipične ishode narudžbe, za testove checker-a (P7).
/// Snimak je ispravan ako <c>ledger</c>, iznosi, dronovi, letovi i slotovi odgovaraju jedni drugima.
/// </summary>
/// <remarks>
/// Svaki ishod dodaje jednu narudžbu sa sagom i vraća njen orderId, pa se više ishoda može spojiti
/// u isti snimak. Računi svih 11 korisnika i svih 12 dronova su uvijek u snimku. Stanje računa se
/// računa iz <c>ledger</c> i narudžbi tek u <see cref="Build"/>. Dva ishoda koja bi zauzela isti
/// red u <c>slots</c> ili isti dron bacaju izuzetak, umjesto da naprave neispravan snimak.
/// Podrazumijevane vrijednosti su iz primjera u db.md 10: user1, odredište (4, 3) i s0 = 29957041.
/// </remarks>
public sealed class SnapshotBuilder
{
    /// <summary>s0 iz db.md 10.</summary>
    public const long DefaultDepartureSlot = 29957041;

    /// <summary>Prvi slot poslije leta do (4, 3) iz db.md 10, kada je narudžba već isporučena.</summary>
    public const long DefaultCurrentSlot = 29957044;

    public const string DefaultUserId = "user1";

    public const int SlotSeconds = 60;

    /// <summary>Trajanje zatvaranja sektora u slotovima (prd.md 4).</summary>
    public const int ClosureSlots = 10;

    public static readonly Sector DefaultDestination = new(4, 3);

    private readonly SystemSlotClock _clock = new(SlotSeconds, takeoffWindowPercent: 25);
    private readonly List<Order> _orders = [];
    private readonly List<LedgerEntry> _ledger = [];
    private readonly SortedDictionary<string, Drone> _drones = new(StringComparer.Ordinal);
    private readonly HashSet<string> _usedDrones = [];
    private readonly List<Assignment> _assignments = [];
    private readonly List<Flight> _flights = [];
    private readonly SortedDictionary<string, SlotCell> _slots = new(StringComparer.Ordinal);
    private readonly List<ReleaseEntry> _releases = [];
    private readonly List<Closure> _closures = [];
    private readonly List<Saga> _sagas = [];
    private int _orderCount;
    private int _closureCount;

    public SnapshotBuilder(long currentSlot = DefaultCurrentSlot)
    {
        CurrentSlot = currentSlot;

        // Seed (db.md 4 i 5): svi računi sa početnim stanjem i svi dronovi slobodni.
        var seededAt = _clock.SlotStart(currentSlot - 100);
        foreach (var userId in World.UserIds)
        {
            _ledger.Add(new LedgerEntry
            {
                TxId = Keys.SeedTxId(userId),
                OrderId = null,
                UserId = userId,
                Type = LedgerType.Seed,
                AmountCents = World.InitialBalanceOf(userId),
                At = seededAt,
            });
        }

        for (var zone = 0; zone < World.ZoneCount; zone++)
        {
            foreach (var droneId in Zones.DroneIdsOf(zone))
                _drones[droneId] = new Drone { DroneId = droneId, Status = DroneStatus.Free };
        }
    }

    /// <summary>Tekući slot u trenutku snimanja.</summary>
    public long CurrentSlot { get; }

    /// <summary>
    /// Svi tipični ispravni snimci, po nazivu: svaki ishod posebno, sa podrazumijevanim vrijednostima,
    /// i svi ishodi zajedno u jednom snimku, sa različitim odredištima.
    /// </summary>
    public static IReadOnlyDictionary<string, SystemSnapshot> Typical()
    {
        var snapshots = new Dictionary<string, SystemSnapshot>
        {
            ["isporučena"] = Single(builder => builder.Delivered()),
            ["otkazana poslije naplate"] = Single(builder => builder.CancelledAfterCharge()),
            ["vraćena poslije oluje"] = Single(builder => builder.RefundedAfterStorm()),
            ["saga u toku, čeka polijetanje"] = Single(builder => builder.InProgress(SagaState.WaitingTakeoff)),
            ["saga u toku, u letu"] = Single(builder => builder.InProgress(SagaState.InFlight)),
        };
        for (var step = 1; step <= 4; step++)
        {
            var failedStep = step;
            snapshots[$"odbijena u koraku {step}"] = Single(builder => builder.Rejected(failedStep));
        }

        var all = new SnapshotBuilder();
        all.Delivered(new Sector(4, 3));
        all.Rejected(1, new Sector(4, 3));
        all.Rejected(2, new Sector(1, 0));
        all.Rejected(3, new Sector(8, 3));
        all.Rejected(4, new Sector(7, 4));
        all.CancelledAfterCharge(new Sector(3, 8));
        all.RefundedAfterStorm(new Sector(9, 8));
        all.InProgress(SagaState.WaitingTakeoff, new Sector(2, 4));
        all.InProgress(SagaState.InFlight, new Sector(2, 9));
        snapshots["svi ishodi zajedno"] = all.Build();

        return snapshots;
    }

    private static SystemSnapshot Single(Action<SnapshotBuilder> add)
    {
        var builder = new SnapshotBuilder();
        add(builder);
        return builder.Build();
    }

    /// <summary>
    /// Isporučena narudžba (db.md 10, red 6): Hold i Charge, sva tri para rezervisana i u <c>Visited</c>,
    /// let Delivered, dodjela Flown, dron Returning do s0 + 2d. Tekući slot mora biti najmanje s0 + d.
    /// </summary>
    public string Delivered(Sector? destination = null, string userId = DefaultUserId, long departureSlot = DefaultDepartureSlot)
    {
        var (orderId, plan) = NewOrder(destination, userId);
        var s0 = departureSlot;
        var d = plan.Distance;
        if (CurrentSlot < FlightMath.DeliverySlot(s0, d))
            throw new InvalidOperationException("Isporučena narudžba traži tekući slot od s0 + d nadalje.");

        var droneId = TakeDrone(plan.Zone);
        var pairs = Pairs(plan, s0, PairState.Reserved);

        AddLedger(LedgerType.Hold, orderId, userId, plan.PriceCents, CreatedAt(s0));
        AddLedger(LedgerType.Charge, orderId, userId, plan.PriceCents, DecidedAt(s0));
        foreach (var pair in pairs)
            AddSlot(new SlotCell { SectorId = pair.SectorId, Slot = pair.Slot, OrderId = orderId, DroneId = droneId, Attempt = 1 });

        AddFlight(orderId, droneId, plan, s0, d, FlightState.Delivered, abortClosureId: null);
        _assignments.Add(new Assignment { OrderId = orderId, DroneId = droneId, State = AssignmentState.Flown });
        SetReturning(droneId, FlightMath.FreeAtSlotAfterDelivery(s0, d));

        AddOrder(orderId, userId, plan, OrderStatus.Delivered, reason: null, failedStep: null,
            charged: plan.PriceCents, refunded: 0, departureSlot: s0);
        AddSaga(orderId, userId, plan, droneId, attempt: 1, s0, pairs, charged: true, failedAttempts: [],
            OrderStatus.Delivered, stopReason: null, failStep: null, stormClosureId: null, abortK: null);
        return orderId;
    }

    /// <summary>
    /// Odbijena narudžba u koraku 1–4, sa razlogom koji taj korak daje u ispravnom toku:
    /// 1 InsufficientFunds (podrazumijevano user0), 2 NoDrone, 3 NoSlot (tri pokušaja odbijena
    /// zatvaranjem prvog sektora rute), 4 TestFailure prije naplate. Iznosi narudžbe su 0.
    /// </summary>
    public string Rejected(int step, Sector? destination = null, string? userId = null, long departureSlot = DefaultDepartureSlot)
    {
        if (step is < Reasons.MinFailStep or > Reasons.MaxFailStep)
            throw new ArgumentOutOfRangeException(nameof(step), step, "Korak je od 1 do 4.");

        userId ??= step == 1 ? World.UserIds[0] : DefaultUserId;
        var (orderId, plan) = NewOrder(destination, userId);
        var s0 = departureSlot;

        if (step == 1)
        {
            // CreateAndHold sa NoFunds upisuje odbijenu narudžbu bez blokade; saga prelazi pravo u Done.
            AddOrder(orderId, userId, plan, OrderStatus.Rejected, StopReason.InsufficientFunds, failedStep: null,
                charged: 0, refunded: 0, departureSlot: null);
            AddSaga(orderId, userId, plan, droneId: null, attempt: 0, departureSlot: null, pairs: [], charged: false,
                failedAttempts: [], OrderStatus.Rejected, StopReason.InsufficientFunds, failStep: null,
                stormClosureId: null, abortK: null);
            return orderId;
        }

        // Koraci 2–4: blokada, pa kompenzacija koja je oslobađa (FinishUnflown sa Release).
        AddLedger(LedgerType.Hold, orderId, userId, plan.PriceCents, CreatedAt(s0));
        AddLedger(LedgerType.Release, orderId, userId, plan.PriceCents, DecidedAt(s0));

        if (step == 2)
        {
            // NoDrone: oslobađanje drona bez dodjele ostavlja trag Released bez drona.
            _assignments.Add(new Assignment { OrderId = orderId, DroneId = null, State = AssignmentState.Released });
            AddOrder(orderId, userId, plan, OrderStatus.Rejected, StopReason.NoDrone, failedStep: null,
                charged: 0, refunded: 0, departureSlot: null);
            AddSaga(orderId, userId, plan, droneId: null, attempt: 0, departureSlot: null, pairs: [], charged: false,
                failedAttempts: [], OrderStatus.Rejected, StopReason.NoDrone, failStep: null,
                stormClosureId: null, abortK: null);
            return orderId;
        }

        var droneId = TakeDrone(plan.Zone);
        _assignments.Add(new Assignment { OrderId = orderId, DroneId = droneId, State = AssignmentState.Released });

        if (step == 3)
        {
            // Prvi sektor rute je zatvoren od s0, pa sva tri pokušaja (s0, s0 + 1, s0 + 2) padaju na prvom paru.
            // Poslije svakog pokušaja oslobađaju se svi njegovi parovi, i Pending (tech.md 5.2).
            var firstSector = plan.Route[0].Id;
            var closureId = AddClosure(firstSector, fromSlot: s0, createdAt: _clock.SlotStart(s0 - 1));
            var failedAttempts = new List<FailedAttempt>();
            ReservedPair[] pairs = [];
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                var attemptSlot = s0 + attempt - 1;
                failedAttempts.Add(new FailedAttempt
                {
                    Attempt = attempt,
                    SectorId = firstSector,
                    Slot = attemptSlot,
                    Cause = ReserveOutcome.Closed,
                    ClosureId = closureId,
                });
                pairs = Pairs(plan, attemptSlot, PairState.Released);
                AddReleases(orderId, attempt, pairs, DecidedAt(s0));
            }

            AddOrder(orderId, userId, plan, OrderStatus.Rejected, StopReason.NoSlot, failedStep: null,
                charged: 0, refunded: 0, departureSlot: null);
            AddSaga(orderId, userId, plan, droneId, attempt: 3, departureSlot: s0 + 2, pairs, charged: false,
                failedAttempts.ToArray(), OrderStatus.Rejected, StopReason.NoSlot, failStep: null,
                stormClosureId: null, abortK: null);
            return orderId;
        }

        // Korak 4: svi parovi su bili rezervisani, otkaz je prije naplate; kompenzacija briše redove u slots.
        var releasedPairs = Pairs(plan, s0, PairState.Released);
        AddReleases(orderId, 1, releasedPairs, DecidedAt(s0));
        AddOrder(orderId, userId, plan, OrderStatus.Rejected, StopReason.TestFailure, failedStep: 4,
            charged: 0, refunded: 0, departureSlot: null);
        AddSaga(orderId, userId, plan, droneId, attempt: 1, s0, releasedPairs, charged: false, failedAttempts: [],
            OrderStatus.Rejected, StopReason.TestFailure, failStep: 4, stormClosureId: null, abortK: null);
        return orderId;
    }

    /// <summary>
    /// Narudžba koju je korisnik otkazao poslije naplate, prije polijetanja: Hold, Charge i Refund,
    /// slotovi i dron oslobođeni, iznosi 0 / C / C.
    /// </summary>
    public string CancelledAfterCharge(Sector? destination = null, string userId = DefaultUserId, long departureSlot = DefaultDepartureSlot)
    {
        var (orderId, plan) = NewOrder(destination, userId);
        var s0 = departureSlot;
        var droneId = TakeDrone(plan.Zone);
        var pairs = Pairs(plan, s0, PairState.Released);

        AddLedger(LedgerType.Hold, orderId, userId, plan.PriceCents, CreatedAt(s0));
        AddLedger(LedgerType.Charge, orderId, userId, plan.PriceCents, DecidedAt(s0));
        AddLedger(LedgerType.Refund, orderId, userId, plan.PriceCents, DecidedAt(s0).AddSeconds(5));
        AddReleases(orderId, 1, pairs, DecidedAt(s0).AddSeconds(5));
        _assignments.Add(new Assignment { OrderId = orderId, DroneId = droneId, State = AssignmentState.Released });

        AddOrder(orderId, userId, plan, OrderStatus.Cancelled, StopReason.UserCancelled, failedStep: null,
            charged: plan.PriceCents, refunded: plan.PriceCents, departureSlot: s0);
        AddSaga(orderId, userId, plan, droneId, attempt: 1, s0, pairs, charged: true, failedAttempts: [],
            OrderStatus.Cancelled, StopReason.UserCancelled, failStep: null, stormClosureId: null, abortK: null);
        return orderId;
    }

    /// <summary>
    /// Narudžba vraćena poslije oluje (db.md 10, drugi primjer): oluja u slotu s0 + k − 1 zatvara
    /// (k + 1)-vi sektor rute od s0 + k. Dron je prošao k sektora, let je Aborted, dron Returning do
    /// s0 + 2k, preostali parovi su oslobođeni, a povrat ide kroz StormRefund.
    /// </summary>
    public string RefundedAfterStorm(Sector? destination = null, string userId = DefaultUserId,
        long departureSlot = DefaultDepartureSlot, int abortK = 2)
    {
        var (orderId, plan) = NewOrder(destination, userId);
        var s0 = departureSlot;
        var d = plan.Distance;
        if (abortK < 1 || abortK >= d)
            throw new ArgumentOutOfRangeException(nameof(abortK), abortK, "k mora biti od 1 do d − 1.");
        if (CurrentSlot < s0 + abortK - 1)
            throw new InvalidOperationException("Vraćena narudžba traži tekući slot od s0 + k − 1 nadalje.");

        var droneId = TakeDrone(plan.Zone);
        var closedSector = plan.Route[abortK].Id;
        var closureId = AddClosure(closedSector, fromSlot: s0 + abortK, createdAt: _clock.SlotStart(s0 + abortK - 1));

        // Parovi do k ostaju rezervisani kao istorija leta; ostali su oslobođeni, obrnutim redom.
        var pairs = Pairs(plan, s0, PairState.Reserved)
            .Select((pair, index) => index < abortK ? pair : pair with { State = PairState.Released })
            .ToArray();
        foreach (var pair in pairs.Take(abortK))
            AddSlot(new SlotCell { SectorId = pair.SectorId, Slot = pair.Slot, OrderId = orderId, DroneId = droneId, Attempt = 1 });
        var refundedAt = _clock.SlotStart(s0 + abortK - 1).AddSeconds(5);
        AddReleases(orderId, 1, pairs.Skip(abortK).Reverse(), refundedAt);

        AddLedger(LedgerType.Hold, orderId, userId, plan.PriceCents, CreatedAt(s0));
        AddLedger(LedgerType.Charge, orderId, userId, plan.PriceCents, DecidedAt(s0));
        AddLedger(LedgerType.StormRefund, orderId, userId, plan.PriceCents, refundedAt);

        AddFlight(orderId, droneId, plan, s0, abortK, FlightState.Aborted, closureId);
        _assignments.Add(new Assignment { OrderId = orderId, DroneId = droneId, State = AssignmentState.Flown });
        SetReturning(droneId, FlightMath.FreeAtSlotAfterAbort(s0, abortK));

        AddOrder(orderId, userId, plan, OrderStatus.Refunded, StopReason.Storm, failedStep: null,
            charged: plan.PriceCents, refunded: plan.PriceCents, departureSlot: s0);
        AddSaga(orderId, userId, plan, droneId, attempt: 1, s0, pairs, charged: true, failedAttempts: [],
            OrderStatus.Refunded, StopReason.Storm, failStep: null, stormClosureId: closureId, abortK: abortK);
        return orderId;
    }

    /// <summary>
    /// Saga u toku, poslije naplate: WaitingTakeoff (s0 = tekući + 1, dron Assigned) ili InFlight
    /// (dron je u letu i prošao je sektore do tekućeg slota). Dodjela je Active, svi parovi rezervisani.
    /// </summary>
    public string InProgress(SagaState state = SagaState.WaitingTakeoff, Sector? destination = null, string userId = DefaultUserId)
    {
        if (state is not (SagaState.WaitingTakeoff or SagaState.InFlight))
            throw new ArgumentOutOfRangeException(nameof(state), state, "Podržani su WaitingTakeoff i InFlight.");

        var (orderId, plan) = NewOrder(destination, userId);
        var d = plan.Distance;
        // U letu: dron je u drugom sektoru tekućeg slota, ili u prvom ako ruta ima samo jedan.
        var s0 = state == SagaState.WaitingTakeoff ? CurrentSlot + 1 : CurrentSlot - (Math.Min(2, d) - 1);
        var droneId = TakeDrone(plan.Zone);
        var pairs = Pairs(plan, s0, PairState.Reserved);

        AddLedger(LedgerType.Hold, orderId, userId, plan.PriceCents, CreatedAt(s0));
        AddLedger(LedgerType.Charge, orderId, userId, plan.PriceCents, DecidedAt(s0));
        foreach (var pair in pairs)
            AddSlot(new SlotCell { SectorId = pair.SectorId, Slot = pair.Slot, OrderId = orderId, DroneId = droneId, Attempt = 1 });
        _assignments.Add(new Assignment { OrderId = orderId, DroneId = droneId, State = AssignmentState.Active });

        OrderStatus status;
        if (state == SagaState.WaitingTakeoff)
        {
            status = OrderStatus.Processing;
            _drones[droneId] = _drones[droneId] with { Status = DroneStatus.Assigned, OrderId = orderId };
        }
        else
        {
            status = OrderStatus.InFlight;
            AddFlight(orderId, droneId, plan, s0, (int)(CurrentSlot - s0 + 1), FlightState.InFlight, abortClosureId: null);
            _drones[droneId] = _drones[droneId] with { Status = DroneStatus.InFlight, OrderId = orderId };
        }

        AddOrder(orderId, userId, plan, status, reason: null, failedStep: null,
            charged: plan.PriceCents, refunded: 0, departureSlot: s0);
        AddSaga(orderId, userId, plan, droneId, attempt: 1, s0, pairs, charged: true, failedAttempts: [],
            stopStatus: null, stopReason: null, failStep: null, stormClosureId: null, abortK: null, state);
        return orderId;
    }

    /// <summary>
    /// Snimak svih dodatih narudžbi. Računi se računaju iz <c>ledger</c> (Balance = Seed + povrati − naplate)
    /// i narudžbi (Held = zbir HeldCents), a broj aktivnih saga iz saga koje nisu Done.
    /// </summary>
    public SystemSnapshot Build()
    {
        var accounts = World.UserIds.Select(userId =>
        {
            var entries = _ledger.Where(entry => entry.UserId == userId).ToArray();
            long Sum(params LedgerType[] types) => entries.Where(entry => types.Contains(entry.Type)).Sum(entry => entry.AmountCents);

            return new Account
            {
                UserId = userId,
                BalanceCents = Sum(LedgerType.Seed, LedgerType.Refund, LedgerType.StormRefund) - Sum(LedgerType.Charge),
                HeldCents = _orders.Where(order => order.UserId == userId).Sum(order => order.HeldCents),
            };
        }).ToArray();

        return new SystemSnapshot
        {
            Accounts = accounts,
            Orders = _orders.ToArray(),
            Ledger = _ledger.ToArray(),
            Drones = _drones.Values.ToArray(),
            Assignments = _assignments.ToArray(),
            Flights = _flights.ToArray(),
            Slots = _slots.Values.ToArray(),
            Releases = _releases.ToArray(),
            Closures = _closures.ToArray(),
            Sagas = _sagas.ToArray(),
            ActiveSagaCount = _sagas.Count(saga => saga.State != SagaState.Done),
            CurrentSlot = CurrentSlot,
        };
    }

    private (string OrderId, RoutePlan Plan) NewOrder(Sector? destination, string userId)
    {
        var result = RoutePlanner.Plan(destination ?? DefaultDestination);
        if (!result.IsOk)
            throw new ArgumentException($"Do odredišta nema rute: {result.Error}.", nameof(destination));

        _orderCount++;
        return (Keys.OrderId(userId, $"snapshot-{_orderCount}"), result.Plan!);
    }

    /// <summary>Trenutak kreiranja narudžbe: u slotu prije s0.</summary>
    private DateTime CreatedAt(long departureSlot) => _clock.SlotStart(departureSlot - 1).AddSeconds(1);

    /// <summary>Trenutak odluke (naplata ili odbijanje): u slotu prije s0.</summary>
    private DateTime DecidedAt(long departureSlot) => _clock.SlotStart(departureSlot - 1).AddSeconds(3);

    /// <summary>Parovi rute za polazak s0: (sektor k, s0 + k − 1).</summary>
    private static ReservedPair[] Pairs(RoutePlan plan, long departureSlot, PairState state) =>
        plan.Route
            .Select((sector, index) => new ReservedPair
            {
                SectorId = sector.Id,
                Slot = FlightMath.SectorSlot(departureSlot, index + 1),
                State = state,
            })
            .ToArray();

    private string TakeDrone(int zone)
    {
        var droneId = Zones.DroneIdsOf(zone).FirstOrDefault(id => !_usedDrones.Contains(id))
            ?? throw new InvalidOperationException($"Zona {zone} nema više slobodnih dronova za snimak.");
        _usedDrones.Add(droneId);
        return droneId;
    }

    /// <summary>Dron poslije isporuke ili prekida; ako je tekući slot već FreeAtSlot, FinishReturn ga je oslobodio.</summary>
    private void SetReturning(string droneId, long freeAtSlot) =>
        _drones[droneId] = CurrentSlot >= freeAtSlot
            ? new Drone { DroneId = droneId, Status = DroneStatus.Free }
            : new Drone { DroneId = droneId, Status = DroneStatus.Returning, FreeAtSlot = freeAtSlot };

    private void AddLedger(LedgerType type, string orderId, string userId, long amountCents, DateTime at)
    {
        var txId = type switch
        {
            LedgerType.Hold => Keys.HoldTxId(orderId),
            LedgerType.Release => Keys.ReleaseTxId(orderId),
            LedgerType.Charge => Keys.ChargeTxId(orderId),
            LedgerType.Refund => Keys.RefundTxId(orderId),
            LedgerType.StormRefund => Keys.StormRefundTxId(orderId),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Seed se upisuje u konstruktoru."),
        };
        _ledger.Add(new LedgerEntry { TxId = txId, OrderId = orderId, UserId = userId, Type = type, AmountCents = amountCents, At = at });
    }

    private void AddSlot(SlotCell cell)
    {
        var key = Keys.SlotKey(cell.SectorId, cell.Slot);
        if (!_slots.TryAdd(key, cell))
            throw new InvalidOperationException($"Red {key} u slots već postoji u snimku.");
    }

    private void AddReleases(string orderId, int attempt, IEnumerable<ReservedPair> pairs, DateTime releasedAt)
    {
        foreach (var pair in pairs)
        {
            _releases.Add(new ReleaseEntry
            {
                Key = Keys.ReleaseKey(orderId, attempt, pair.SectorId),
                Mark = new ReleaseMark { Slot = pair.Slot, ReleasedAt = releasedAt },
            });
        }
    }

    /// <summary>Zatvaranje od <paramref name="fromSlot"/> za <see cref="ClosureSlots"/> slotova, sa ClosureId u svakom redu.</summary>
    private string AddClosure(string sectorId, long fromSlot, DateTime createdAt)
    {
        _closureCount++;
        var closureId = Keys.ClosureId(new Guid($"00000000-0000-0000-0000-{_closureCount:D12}"));
        var toSlot = fromSlot + ClosureSlots - 1;

        _closures.Add(new Closure { ClosureId = closureId, SectorId = sectorId, FromSlot = fromSlot, ToSlot = toSlot, CreatedAt = createdAt });
        for (var slot = fromSlot; slot <= toSlot; slot++)
            AddSlot(new SlotCell { SectorId = sectorId, Slot = slot, ClosureId = closureId });

        return closureId;
    }

    /// <summary>Let sa prvih <paramref name="visitedCount"/> sektora rute u <c>Visited</c>.</summary>
    private void AddFlight(string orderId, string droneId, RoutePlan plan, long departureSlot, int visitedCount,
        FlightState state, string? abortClosureId)
    {
        _flights.Add(new Flight
        {
            OrderId = orderId,
            DroneId = droneId,
            Route = plan.SectorIds(),
            DepartureSlot = departureSlot,
            Visited = Pairs(plan, departureSlot, PairState.Reserved)
                .Take(visitedCount)
                .Select(pair => new SectorPass { SectorId = pair.SectorId, Slot = pair.Slot })
                .ToArray(),
            State = state,
            AbortClosureId = abortClosureId,
        });
    }

    private void AddOrder(string orderId, string userId, RoutePlan plan, OrderStatus status, StopReason? reason,
        int? failedStep, long charged, long refunded, long? departureSlot)
    {
        var createdAt = CreatedAt(departureSlot ?? DefaultDepartureSlot);
        _orders.Add(new Order
        {
            OrderId = orderId,
            UserId = userId,
            DestX = plan.Destination.X,
            DestY = plan.Destination.Y,
            PriceCents = plan.PriceCents,
            Status = status,
            Reason = reason,
            FailedStep = failedStep,
            // U svim ishodima ovog builder-a blokada je već naplaćena ili oslobođena.
            HeldCents = 0,
            ChargedCents = charged,
            RefundedCents = refunded,
            DepartureSlot = departureSlot,
            CreatedAt = createdAt,
            UpdatedAt = _clock.SlotStart(CurrentSlot),
        });
    }

    private void AddSaga(string orderId, string userId, RoutePlan plan, string? droneId, int attempt, long? departureSlot,
        ReservedPair[] pairs, bool charged, FailedAttempt[] failedAttempts, OrderStatus? stopStatus, StopReason? stopReason,
        int? failStep, string? stormClosureId, int? abortK, SagaState state = SagaState.Done)
    {
        var s0 = departureSlot ?? DefaultDepartureSlot;
        _sagas.Add(new Saga
        {
            OrderId = orderId,
            UserId = userId,
            DestX = plan.Destination.X,
            DestY = plan.Destination.Y,
            Route = plan.SectorIds(),
            PriceCents = plan.PriceCents,
            State = state,
            DroneId = droneId,
            Attempt = attempt,
            DepartureSlot = departureSlot,
            Pairs = pairs,
            Charged = charged,
            CompensationStep = null,
            FailedAttempts = failedAttempts,
            StopStatus = stopStatus,
            StopReason = stopReason,
            StormClosureId = stormClosureId,
            AbortK = abortK,
            FailStep = failStep,
            CreatedAt = CreatedAt(s0),
            UpdatedAt = _clock.SlotStart(CurrentSlot),
            // Odbijanje i uspješna naplata upisuju DecidedAt (db.md 7).
            DecidedAt = charged || stopStatus == OrderStatus.Rejected ? DecidedAt(s0) : null,
        });
    }
}
