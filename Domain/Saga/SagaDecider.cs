namespace Domain;

/// <summary>
/// Odluke sage kao čiste funkcije (tech.md 5.5, T14). <see cref="Next"/> iz upisanog stanja kaže šta je
/// sljedeće, a <see cref="Apply"/> iz poznatog ishoda poziva pravi novo stanje, po tabeli prelaza iz
/// db.md 7. Rezervacija ide po tech.md 5.2, polijetanje po tech.md 6.2, kompenzacija po tech.md 5.3, a
/// oluja po tech.md 7.
/// </summary>
public static class SagaDecider
{
    /// <summary>Ukupan broj pokušaja rezervacije (prd.md 5.4).</summary>
    public const int MaxReserveAttempts = 3;

    private const int FailStepAssign = 2;
    private const int FailStepReserve = 3;
    private const int FailStepCharge = 4;

    /// <summary>Šta je sljedeće za sagu u upisanom stanju.</summary>
    public static SagaDecision Next(Saga saga, IReadOnlyCollection<Signal> signals, ISlotClock clock)
    {
        ArgumentNullException.ThrowIfNull(saga);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(clock);

        // Otkazivanje ili oluja prije pivota (tech.md 5.1, korak 2). U Creating i Charging se primjenjuje tek
        // poslije poznatog ishoda CreateAndHold ili Charge (db.md 7): uz Held saga kreće iz Assigning, a uz
        // Charged iz WaitingTakeoff. Uz NoFunds ili TestFailure saga je već Done, pa se signal zanemaruje.
        if (IsStoppable(saga.State) && FirstStopSignal(saga, signals) is { } stop)
            return new SagaDecision.Save(StopBeforeTakeoff(saga, stop, clock));

        return saga.State switch
        {
            SagaState.Creating => new SagaDecision.Call(new CreateAndHoldCall(
                saga.OrderId, saga.UserId, saga.DestX, saga.DestY, saga.PriceCents, ForceReject: saga.FailStep == 1)),
            SagaState.Assigning => new SagaDecision.Call(new SetStatusCall(saga.UserId, saga.OrderId, OrderStatus.Processing)),
            SagaState.Reserving => NextReserving(saga, clock),
            SagaState.Charging => saga.FailStep == FailStepCharge
                ? new SagaDecision.Save(TestFailure(saga, clock))
                : new SagaDecision.Call(new ChargeCall(saga.UserId, saga.OrderId, DepartureSlotOf(saga))),
            SagaState.WaitingTakeoff => NextWaitingTakeoff(saga, clock),
            SagaState.TakingOff => new SagaDecision.Call(ConfirmEntry(saga, 0)),
            SagaState.InFlight => NextInFlight(saga, signals, clock),
            SagaState.Compensating => NextCompensating(saga),
            SagaState.StormReturning => NextStormReturning(saga),
            SagaState.Done => new SagaDecision.Finish(saga),
            _ => throw new ArgumentOutOfRangeException(nameof(saga), saga.State, "Nepoznato stanje sage."),
        };
    }

    /// <summary>
    /// Novo stanje sage iz poznatog ishoda poziva <paramref name="call"/>, koji je napravio
    /// <see cref="Next"/> ili prethodni Apply za istu sagu. Poziv koji ne pripada stanju sage, ili ishod
    /// koji ne pripada pozivu, je greška u kodu i baca izuzetak.
    /// </summary>
    public static SagaDecision Apply(Saga saga, SagaCall call, SagaCallResult result, ISlotClock clock)
    {
        ArgumentNullException.ThrowIfNull(saga);
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(clock);

        return (saga.State, call, result.Outcome) switch
        {
            (SagaState.Creating, CreateAndHoldCall, CreateAndHoldOutcome outcome) => ApplyCreateAndHold(saga, outcome, clock),
            (SagaState.Assigning, SetStatusCall { Status: OrderStatus.Processing }, SetStatusOutcome outcome) =>
                ApplyProcessing(saga, outcome, clock),
            (SagaState.Assigning, AssignCall, AssignOutcome outcome) => ApplyAssign(saga, outcome, result.DroneId, clock),
            (SagaState.Reserving, ReserveCall reserve, ReserveOutcome outcome) =>
                ApplyReserve(saga, reserve, outcome, result.ClosureId, clock),
            (SagaState.Reserving, ReleaseSlotCall release, SlotReleaseOutcome) => ApplyReleaseSlot(saga, release, clock),
            (SagaState.Charging, ChargeCall, ChargeOutcome outcome) => ApplyCharge(saga, outcome, clock),
            (SagaState.TakingOff, ConfirmEntryCall confirm, ConfirmEntryOutcome outcome) =>
                ApplyConfirmEntry(saga, confirm, outcome, result.ClosureId, clock),
            (SagaState.TakingOff, ReleaseDroneCall release, DroneReleaseOutcome outcome) =>
                ApplyStormBeforeTakeOff(saga, release, outcome, clock),
            (SagaState.TakingOff, TakeOffCall, TakeOffOutcome outcome) => ApplyTakeOff(saga, outcome, clock),
            (SagaState.TakingOff, SetStatusCall { Status: OrderStatus.InFlight }, SetStatusOutcome outcome) =>
                outcome == SetStatusOutcome.Ok
                    ? new SagaDecision.Save(Move(saga, SagaState.InFlight, clock))
                    : Unexpected(saga, $"SetStatus u letu vratio {outcome}"),
            (SagaState.InFlight, SetStatusCall { Status: OrderStatus.Delivered }, SetStatusOutcome outcome) =>
                outcome == SetStatusOutcome.Ok
                    ? new SagaDecision.Finish(Stop(saga, SagaState.Done, OrderStatus.Delivered, null, clock))
                    : Unexpected(saga, $"SetStatus isporučena vratio {outcome}"),
            (SagaState.StormReturning, AbortCall, AbortOutcome outcome) => ApplyAbort(saga, outcome, result.AbortK, clock),
            (SagaState.StormReturning, SetStatusCall { Status: OrderStatus.Delivered }, SetStatusOutcome outcome) =>
                outcome == SetStatusOutcome.Ok
                    // Isporučenu narudžbu oluja nije pogodila (tech.md 7).
                    ? new SagaDecision.Finish(
                        Stop(saga, SagaState.Done, OrderStatus.Delivered, null, clock) with { StormClosureId = null })
                    : Unexpected(saga, $"SetStatus isporučena vratio {outcome}"),
            (SagaState.StormReturning, ReleaseSlotCall release, SlotReleaseOutcome) => ApplyReleaseSlot(saga, release, clock),
            (SagaState.StormReturning, StormRefundCall, StormRefundOutcome outcome) =>
                outcome == StormRefundOutcome.Ok
                    // StopStatus i StopReason ostaju iz prelaza u StormReturning (db.md 7).
                    ? new SagaDecision.Finish(Move(saga, SagaState.Done, clock))
                    : Unexpected(saga, $"StormRefund vratio {outcome}"),
            (SagaState.Compensating, RefundChargeCall, RefundChargeOutcome outcome) =>
                outcome == RefundChargeOutcome.Ok
                    ? new SagaDecision.Save(Touch(saga, clock) with { CompensationStep = CompensationStep.ReleaseSlots })
                    : Unexpected(saga, $"RefundCharge vratio {outcome}"),
            (SagaState.Compensating, ReleaseSlotCall release, SlotReleaseOutcome) => new SagaDecision.Save(
                WithPair(saga, PairIndex(saga, release.Attempt, release.SectorId, release.Slot), PairState.Released, clock)
                    with { CompensationStep = CompensationStep.ReleaseSlots }),
            (SagaState.Compensating, ReleaseDroneCall, DroneReleaseOutcome outcome) =>
                outcome == DroneReleaseOutcome.Ok
                    ? new SagaDecision.Save(Touch(saga, clock) with { CompensationStep = CompensationStep.FinishOrder })
                    : Unexpected(saga, $"Release drona vratio {outcome}"),
            (SagaState.Compensating, FinishUnflownCall, FinishUnflownOutcome outcome) =>
                outcome == FinishUnflownOutcome.Ok
                    // StopStatus i StopReason ostaju iz prelaza u Compensating (db.md 7).
                    ? new SagaDecision.Finish(Move(saga, SagaState.Done, clock) with { CompensationStep = null })
                    : Unexpected(saga, $"FinishUnflown vratio {outcome}"),
            _ => throw new ArgumentException(
                $"Poziv {call.GetType().Name} sa ishodom {result.Outcome} ne pripada sagi u stanju {saga.State}.",
                nameof(call)),
        };
    }

    // Korak 1 i 2.

    private static SagaDecision ApplyCreateAndHold(Saga saga, CreateAndHoldOutcome outcome, ISlotClock clock) => outcome switch
    {
        CreateAndHoldOutcome.Held => new SagaDecision.Save(Move(saga, SagaState.Assigning, clock)),
        CreateAndHoldOutcome.NoFunds =>
            new SagaDecision.Finish(Stop(saga, SagaState.Done, OrderStatus.Rejected, StopReason.InsufficientFunds, clock)),
        CreateAndHoldOutcome.TestFailure =>
            new SagaDecision.Finish(Stop(saga, SagaState.Done, OrderStatus.Rejected, StopReason.TestFailure, clock)),
        // Narudžbu u drugom konačnom stanju upisuje samo kompenzacija, a saga je još u Creating.
        _ => Unexpected(saga, $"CreateAndHold vratio {outcome}"),
    };

    private static SagaDecision ApplyProcessing(Saga saga, SetStatusOutcome outcome, ISlotClock clock)
    {
        if (outcome != SetStatusOutcome.Ok)
            return Unexpected(saga, $"SetStatus u obradi vratio {outcome}");

        // Testni otkaz koraka 2 važi tek poslije SetStatus u obradi, kao i NoDrone (db.md 7).
        if (saga.FailStep == FailStepAssign)
            return new SagaDecision.Save(TestFailure(saga, clock));

        return new SagaDecision.Call(new AssignCall(saga.OrderId, ZoneIdOf(saga)));
    }

    private static SagaDecision ApplyAssign(Saga saga, AssignOutcome outcome, string? droneId, ISlotClock clock)
    {
        switch (outcome)
        {
            case AssignOutcome.Assigned:
                if (string.IsNullOrEmpty(droneId))
                    throw new ArgumentException("Uz Assigned mora doći droneId.", nameof(droneId));

                var assigned = Move(saga, SagaState.Reserving, clock) with { DroneId = droneId };
                var s0 = clock.CurrentSlot + 1 + (saga.DepartureDelaySlots ?? 0);
                return new SagaDecision.Save(StartAttempt(assigned, 1, s0));

            case AssignOutcome.NoDrone:
                return new SagaDecision.Save(Compensate(saga, OrderStatus.Rejected, StopReason.NoDrone, clock));

            default:
                // Released ili Flown dodjela postoji tek poslije kompenzacije ove sage.
                return Unexpected(saga, $"Assign vratio {outcome}");
        }
    }

    // Korak 3: rezervacija (tech.md 5.2).

    private static SagaDecision NextReserving(Saga saga, ISlotClock clock)
    {
        // Prvi pokušaj počinje Apply za Assigned, pa saga u Reserving uvijek ima s0.
        var s0 = DepartureSlotOf(saga);

        if (saga.FailedAttempts.Any(failed => failed.Attempt == saga.Attempt))
        {
            // Pokušaj nije uspio: oslobodi sve parove pokušaja obrnutim redom, i Pending (Release je idempotentan).
            var release = Array.FindLastIndex(saga.Pairs, pair => pair.State != PairState.Released);
            if (release >= 0)
            {
                var pair = saga.Pairs[release];
                return new SagaDecision.Call(new ReleaseSlotCall(saga.OrderId, saga.Attempt, pair.SectorId, pair.Slot));
            }

            if (saga.Attempt >= MaxReserveAttempts)
                return new SagaDecision.Save(Compensate(saga, OrderStatus.Rejected, StopReason.NoSlot, clock));

            var nextS0 = Math.Max(s0 + 1, clock.CurrentSlot + 1);
            return new SagaDecision.Save(StartAttempt(Move(saga, SagaState.Reserving, clock), saga.Attempt + 1, nextS0));
        }

        var next = Array.FindIndex(saga.Pairs, pair => pair.State != PairState.Reserved);
        if (next < 0)
            return new SagaDecision.Save(Move(saga, SagaState.Charging, clock));

        var nextPair = saga.Pairs[next];

        // Početak s0 tokom rezervacije je neuspjeli pokušaj, i kada je uzrok pad replike.
        if (clock.CurrentSlot >= s0)
            return new SagaDecision.Save(FailAttempt(saga, nextPair, ReserveOutcome.SlotStarted, null, clock));

        // Testni otkaz koraka 3: posljednji par se tretira kao odbijen bez poziva, i nema novog pokušaja.
        if (saga.FailStep == FailStepReserve && next == saga.Pairs.Length - 1)
            return new SagaDecision.Save(TestFailure(saga, clock));

        var delay = next > 0 ? saga.ReserveDelayMs : null;
        return new SagaDecision.Call(new ReserveCall(
            saga.OrderId, DroneIdOf(saga), saga.Attempt, nextPair.SectorId, nextPair.Slot, delay));
    }

    private static SagaDecision ApplyReserve(Saga saga, ReserveCall call, ReserveOutcome outcome, string? closureId, ISlotClock clock)
    {
        var index = PairIndex(saga, call.Attempt, call.SectorId, call.Slot);
        var pair = saga.Pairs[index];

        if (outcome == ReserveOutcome.Reserved)
            return new SagaDecision.Save(WithPair(saga, index, PairState.Reserved, clock));

        if (outcome == ReserveOutcome.Closed && string.IsNullOrEmpty(closureId))
            throw new ArgumentException("Uz Closed mora doći closureId.", nameof(closureId));

        // Taken, Closed, SlotStarted ili AlreadyReleased: pokušaj nije uspio.
        return new SagaDecision.Save(FailAttempt(saga, pair, outcome, outcome == ReserveOutcome.Closed ? closureId : null, clock));
    }

    private static SagaDecision ApplyReleaseSlot(Saga saga, ReleaseSlotCall call, ISlotClock clock)
    {
        var index = PairIndex(saga, call.Attempt, call.SectorId, call.Slot);
        return new SagaDecision.Save(WithPair(saga, index, PairState.Released, clock));
    }

    private static Saga StartAttempt(Saga saga, int attempt, long departureSlot) => saga with
    {
        Attempt = attempt,
        DepartureSlot = departureSlot,
        Pairs = saga.Route
            .Select((sectorId, i) => new ReservedPair
            {
                SectorId = sectorId,
                Slot = FlightMath.SectorSlot(departureSlot, i + 1),
                State = PairState.Pending,
            })
            .ToArray(),
    };

    private static Saga FailAttempt(Saga saga, ReservedPair pair, ReserveOutcome cause, string? closureId, ISlotClock clock) =>
        Touch(saga, clock) with
        {
            FailedAttempts =
            [
                .. saga.FailedAttempts,
                new FailedAttempt
                {
                    Attempt = saga.Attempt,
                    SectorId = pair.SectorId,
                    Slot = pair.Slot,
                    Cause = cause,
                    ClosureId = closureId,
                },
            ],
        };

    private static Saga WithPair(Saga saga, int index, PairState state, ISlotClock clock)
    {
        var pairs = (ReservedPair[])saga.Pairs.Clone();
        pairs[index] = pairs[index] with { State = state };
        return Touch(saga, clock) with { Pairs = pairs };
    }

    private static int PairIndex(Saga saga, int attempt, string sectorId, long slot)
    {
        var index = attempt == saga.Attempt
            ? Array.FindIndex(saga.Pairs, pair => pair.SectorId == sectorId && pair.Slot == slot)
            : -1;

        return index >= 0
            ? index
            : throw new ArgumentException(
                $"Par ({sectorId}, {slot}) pokušaja {attempt} nije u tekućem pokušaju {saga.Attempt} sage.", nameof(sectorId));
    }

    // Korak 4: naplata.

    private static SagaDecision ApplyCharge(Saga saga, ChargeOutcome outcome, ISlotClock clock)
    {
        // Narudžba je u obradi i iznos je blokiran, pa NotProcessing znači grešku u kodu (db.md 7).
        if (outcome != ChargeOutcome.Charged)
            return Unexpected(saga, $"Charge vratio {outcome}");

        return new SagaDecision.Save(Move(saga, SagaState.WaitingTakeoff, clock) with
        {
            Charged = true,
            DecidedAt = clock.UtcNow,
        });
    }

    // Korak 5: polijetanje (tech.md 6.2).

    private static SagaDecision NextWaitingTakeoff(Saga saga, ISlotClock clock)
    {
        var s0 = DepartureSlotOf(saga);
        var start = clock.SlotStart(s0);
        var now = clock.UtcNow;

        if (now < start)
            return new SagaDecision.Wait(start);

        if (clock.IsInTakeoffWindow(s0, now))
            return new SagaDecision.BeginTakeoff(Move(saga, SagaState.TakingOff, clock));

        // Prozor za polijetanje je prošao, npr. poslije failover-a: TakeOff se ne poziva.
        return new SagaDecision.Save(Compensate(saga, OrderStatus.Cancelled, StopReason.MissedDeparture, clock));
    }

    private static SagaDecision ApplyConfirmEntry(
        Saga saga, ConfirmEntryCall call, ConfirmEntryOutcome outcome, string? closureId, ISlotClock clock)
    {
        var index = PairIndex(saga, saga.Attempt, call.SectorId, call.Slot);

        switch (outcome)
        {
            case ConfirmEntryOutcome.Open:
                return index + 1 < saga.Pairs.Length
                    ? new SagaDecision.Call(ConfirmEntry(saga, index + 1))
                    : new SagaDecision.Call(new TakeOffCall(saga.OrderId, ZoneIdOf(saga), saga.Route, DepartureSlotOf(saga)));

            case ConfirmEntryOutcome.Closed:
                if (string.IsNullOrEmpty(closureId))
                    throw new ArgumentException("Uz Closed mora doći closureId.", nameof(closureId));

                // Korak je možda ponovljen poslije pada, a TakeOff je ranije uspio. Release drona to
                // provjerava, a uz Ok dron više ne može poletjeti (tech.md 6.2).
                return new SagaDecision.Call(new ReleaseDroneCall(saga.OrderId, ZoneIdOf(saga)) { StormClosureId = closureId });

            default:
                // Svi parovi su rezervisani, pa NotReserved prije polijetanja znači grešku u kodu (tech.md 5.5).
                return Unexpected(saga, $"ConfirmEntry ({call.SectorId}, {call.Slot}) prije polijetanja vratio {outcome}");
        }
    }

    private static SagaDecision ApplyStormBeforeTakeOff(Saga saga, ReleaseDroneCall call, DroneReleaseOutcome outcome, ISlotClock clock)
    {
        if (string.IsNullOrEmpty(call.StormClosureId))
            throw new ArgumentException("Release drona u TakingOff ide samo poslije ConfirmEntry Closed.", nameof(call));

        return outcome switch
        {
            DroneReleaseOutcome.Ok => new SagaDecision.Save(
                Compensate(saga, OrderStatus.Cancelled, StopReason.Storm, clock) with { StormClosureId = call.StormClosureId }),
            // Pivot je pređen: korak se završava kao poslije TakeOff Ok, a oluja se obrađuje u letu (tech.md 7).
            _ => new SagaDecision.Call(new SetStatusCall(saga.UserId, saga.OrderId, OrderStatus.InFlight)),
        };
    }

    private static SagaDecision ApplyTakeOff(Saga saga, TakeOffOutcome outcome, ISlotClock clock) => outcome switch
    {
        // Pivot je pređen; korak se završava sa SetStatus u letu (tech.md 5.5).
        TakeOffOutcome.Ok => new SagaDecision.Call(new SetStatusCall(saga.UserId, saga.OrderId, OrderStatus.InFlight)),
        TakeOffOutcome.TooLate =>
            new SagaDecision.Save(Compensate(saga, OrderStatus.Cancelled, StopReason.MissedDeparture, clock)),
        _ => Unexpected(saga, $"TakeOff vratio {outcome}"),
    };

    private static ConfirmEntryCall ConfirmEntry(Saga saga, int index)
    {
        var pair = saga.Pairs[index];
        return new ConfirmEntryCall(saga.OrderId, pair.SectorId, pair.Slot);
    }

    // Kompenzacija (tech.md 5.3).

    /// <summary>
    /// Stanja iz kojih otkazivanje ili oluja odmah vodi u Compensating (db.md 7). Creating i Charging čekaju
    /// ishod svog poziva, jer FinishUnflown za već odbijenu narudžbu i za nevraćenu naplatu vraća NotAllowed.
    /// </summary>
    private static bool IsStoppable(SagaState state) =>
        state is SagaState.Assigning or SagaState.Reserving or SagaState.WaitingTakeoff;

    /// <summary>Prelaz u Compensating, sa prvim korakom kompenzacije za stanje iz kojeg saga staje.</summary>
    private static Saga Compensate(Saga saga, OrderStatus status, StopReason reason, ISlotClock clock) =>
        Stop(saga, SagaState.Compensating, status, reason, clock) with { CompensationStep = FirstCompensationStep(saga) };

    /// <summary>
    /// Kompenzuje se samo korak čiji je poziv mogao biti poslat, i kada mu je ishod nepoznat: iz Creating
    /// samo FinishOrder (ova verzija tamo ne kompenzuje, grana je zaštita), iz Assigning i Release drona, iz Reserving i Charging i slotovi, a poslije naplate
    /// i povrat novca. Uz testni otkaz koraka 2 Assign nije pozvan, pa se dron ne oslobađa (tech.md 9).
    /// </summary>
    private static CompensationStep FirstCompensationStep(Saga saga) => saga.State switch
    {
        SagaState.Creating => CompensationStep.FinishOrder,
        SagaState.Assigning => saga.FailStep == FailStepAssign ? CompensationStep.FinishOrder : CompensationStep.ReleaseDrone,
        SagaState.Reserving or SagaState.Charging => CompensationStep.ReleaseSlots,
        SagaState.WaitingTakeoff or SagaState.TakingOff => CompensationStep.Refund,
        _ => throw new InvalidOperationException($"Saga u stanju {saga.State} se ne kompenzuje."),
    };

    /// <summary>
    /// Sljedeći poziv kompenzacije, od upisanog koraka: povrat novca, slotovi obrnutim redom, dron, pa
    /// FinishUnflown. Korak bez posla (nema naplate ili slobodnog para) se preskače bez upisa.
    /// </summary>
    private static SagaDecision NextCompensating(Saga saga)
    {
        var step = saga.CompensationStep
            ?? throw new InvalidOperationException("Saga u stanju Compensating nema CompensationStep.");

        if (step == CompensationStep.Refund && saga.Charged)
            return new SagaDecision.Call(new RefundChargeCall(saga.UserId, saga.OrderId));

        if (step <= CompensationStep.ReleaseSlots && LastPairToRelease(saga) is int index)
        {
            var pair = saga.Pairs[index];
            return new SagaDecision.Call(new ReleaseSlotCall(saga.OrderId, saga.Attempt, pair.SectorId, pair.Slot));
        }

        if (step <= CompensationStep.ReleaseDrone)
            return new SagaDecision.Call(new ReleaseDroneCall(saga.OrderId, ZoneIdOf(saga)));

        var status = saga.StopStatus ?? throw new InvalidOperationException("Saga u stanju Compensating nema StopStatus.");
        var reason = saga.StopReason ?? throw new InvalidOperationException("Saga u stanju Compensating nema StopReason.");
        return new SagaDecision.Call(new FinishUnflownCall(
            saga.UserId, saga.OrderId, saga.DestX, saga.DestY, saga.PriceCents,
            status, reason, reason == StopReason.TestFailure ? saga.FailStep : null));
    }

    /// <summary>
    /// Posljednji par tekućeg pokušaja koji nije Released, i Pending, jer je Reserve možda uspio (db.md 7).
    /// Uz testni otkaz koraka 3 posljednji par rute se preskače: Reserve za njega nije pozvan (tech.md 9).
    /// </summary>
    private static int? LastPairToRelease(Saga saga)
    {
        var count = saga.FailStep == FailStepReserve ? saga.Pairs.Length - 1 : saga.Pairs.Length;
        for (var i = count - 1; i >= 0; i--)
        {
            if (saga.Pairs[i].State != PairState.Released)
                return i;
        }

        return null;
    }

    // Korak 6: isporuka ili prekid leta (tech.md 7).

    private static SagaDecision NextInFlight(Saga saga, IReadOnlyCollection<Signal> signals, ISlotClock clock)
    {
        // Isporučen let se više ne može prekinuti, pa se obavještenje o oluji tada ne gleda.
        if (FlightEvent(saga, signals, DroneEventType.Delivered) is not null)
            return new SagaDecision.Call(new SetStatusCall(saga.UserId, saga.OrderId, OrderStatus.Delivered));

        // DroneService je već prekinuo let: važi oluja iz događaja, a ne iz obavještenja koje je možda stiglo.
        var closureId = FlightEvent(saga, signals, DroneEventType.Aborted) is { } aborted
            ? aborted.ClosureId ?? throw new InvalidOperationException("Događaj Aborted nema ClosureId.")
            : FirstStorm(saga, signals)?.Storm?.ClosureId;

        return closureId is null
            ? new SagaDecision.Wait(null)
            : new SagaDecision.Save(Stop(saga, SagaState.StormReturning, OrderStatus.Refunded, StopReason.Storm, clock)
                with { StormClosureId = closureId });
    }

    private static DroneEvent? FlightEvent(Saga saga, IReadOnlyCollection<Signal> signals, DroneEventType type) =>
        signals
            .Where(signal => signal.Type == SignalType.Flight)
            .Select(signal => signal.Flight)
            .FirstOrDefault(flight => flight?.Type == type && flight.OrderId == saga.OrderId);

    // Oluja (tech.md 7).

    /// <summary>
    /// Obavještenje za par koji saga drži u tekućem pokušaju: isti Attempt, sektor i slot, a par je Pending
    /// ili Reserved. Ostala se zanemaruju, npr. za raniji pokušaj ili za već oslobođen par.
    /// </summary>
    private static bool IsStormForHeldPair(Saga saga, Signal signal) =>
        signal is { Type: SignalType.Storm, Storm: { } notice }
        && notice.OrderId == saga.OrderId
        && notice.Attempt == saga.Attempt
        && saga.Pairs.Any(pair =>
            pair.SectorId == notice.SectorId && pair.Slot == notice.Slot && pair.State != PairState.Released);

    /// <summary>Najranija oluja za par koji saga drži, ili null.</summary>
    private static Signal? FirstStorm(Saga saga, IReadOnlyCollection<Signal> signals) =>
        signals.Where(signal => IsStormForHeldPair(saga, signal)).MinBy(signal => signal.At);

    /// <summary>
    /// Signal koji zaustavlja sagu prije polijetanja: otkazivanje ili oluja, onaj sa najranijim At. Uz isti
    /// At prednost ima otkazivanje (db.md 7).
    /// </summary>
    private static Signal? FirstStopSignal(Saga saga, IReadOnlyCollection<Signal> signals)
    {
        var cancel = signals.FirstOrDefault(signal => signal.Type == SignalType.Cancel);
        var storm = FirstStorm(saga, signals);
        return cancel is not null && (storm is null || cancel.At <= storm.At) ? cancel : storm;
    }

    private static Saga StopBeforeTakeoff(Saga saga, Signal stop, ISlotClock clock) => stop.Storm is { } notice
        ? Compensate(saga, OrderStatus.Cancelled, StopReason.Storm, clock) with { StormClosureId = notice.ClosureId }
        : Compensate(saga, OrderStatus.Cancelled, StopReason.UserCancelled, clock);

    /// <summary>
    /// Sljedeći poziv u StormReturning: Abort dok k nije poznat, zatim Release parova iza k obrnutim redom,
    /// pa StormRefund. Parovi do k ostaju rezervisani kao istorija leta.
    /// </summary>
    private static SagaDecision NextStormReturning(Saga saga)
    {
        if (saga.AbortK is not int k)
        {
            var closureId = saga.StormClosureId
                ?? throw new InvalidOperationException("Saga u stanju StormReturning nema StormClosureId.");
            return new SagaDecision.Call(new AbortCall(saga.OrderId, ZoneIdOf(saga), closureId));
        }

        // Par sa indeksom k u nizu je (k + 1)-vi sektor rute.
        for (var i = saga.Pairs.Length - 1; i >= k; i--)
        {
            var pair = saga.Pairs[i];
            if (pair.State != PairState.Released)
                return new SagaDecision.Call(new ReleaseSlotCall(saga.OrderId, saga.Attempt, pair.SectorId, pair.Slot));
        }

        return new SagaDecision.Call(new StormRefundCall(saga.UserId, saga.OrderId));
    }

    private static SagaDecision ApplyAbort(Saga saga, AbortOutcome outcome, int? abortK, ISlotClock clock)
    {
        switch (outcome)
        {
            case AbortOutcome.Aborted:
                // Prvi sektor se upisuje pri polijetanju, pa je k od 1 do dužine rute (tech.md 6.2).
                if (abortK is not int k || k < 1 || k > saga.Pairs.Length)
                    throw new ArgumentException($"Uz Aborted mora doći k od 1 do {saga.Pairs.Length}, a ne {abortK}.", nameof(abortK));

                return new SagaDecision.Save(Touch(saga, clock) with { AbortK = k });

            case AbortOutcome.AlreadyDelivered:
                return new SagaDecision.Call(new SetStatusCall(saga.UserId, saga.OrderId, OrderStatus.Delivered));

            default:
                // Let postoji od polijetanja i ostaje kao istorija (db.md 5).
                return Unexpected(saga, $"Abort vratio {outcome}");
        }
    }

    // Zajedničko.

    /// <summary>Prelaz u drugo stanje; prelaz koji <see cref="SagaTransitions"/> ne dozvoljava je greška u kodu.</summary>
    private static Saga Move(Saga saga, SagaState to, ISlotClock clock)
    {
        if (!SagaTransitions.IsAllowed(saga.State, to))
            throw new InvalidOperationException($"Prelaz sage {saga.State} → {to} nije dozvoljen.");

        return Touch(saga, clock) with { State = to };
    }

    /// <summary>
    /// Prelaz u Compensating, StormReturning ili Done sa konačnim stanjem i razlogom. Uz odbijanje se upisuje DecidedAt
    /// (db.md 7). Prvi korak kompenzacije postavlja <see cref="Compensate"/>.
    /// </summary>
    private static Saga Stop(Saga saga, SagaState to, OrderStatus status, StopReason? reason, ISlotClock clock) =>
        Move(saga, to, clock) with
        {
            StopStatus = status,
            StopReason = reason,
            DecidedAt = status == OrderStatus.Rejected ? clock.UtcNow : saga.DecidedAt,
        };

    private static Saga TestFailure(Saga saga, ISlotClock clock) =>
        Compensate(saga, OrderStatus.Rejected, StopReason.TestFailure, clock);

    private static Saga Touch(Saga saga, ISlotClock clock) => saga with { UpdatedAt = clock.UtcNow };

    private static SagaDecision Unexpected(Saga saga, string what) =>
        new SagaDecision.Unexpected($"{what} u stanju {saga.State}; ishod nije moguć u ispravnom toku.");

    private static long DepartureSlotOf(Saga saga) =>
        saga.DepartureSlot ?? throw new InvalidOperationException($"Saga u stanju {saga.State} nema DepartureSlot.");

    private static string DroneIdOf(Saga saga) =>
        saga.DroneId ?? throw new InvalidOperationException($"Saga u stanju {saga.State} nema DroneId.");

    private static string ZoneIdOf(Saga saga) => Keys.ZoneId(Zones.Of(new Sector(saga.DestX, saga.DestY)));
}
