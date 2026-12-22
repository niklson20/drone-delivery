using Domain;
using Xunit;

namespace Tests;

/// <summary>
/// SagaDecider za korake 1–5 i isporuku (zadatak 4.1, db.md 7 i 10, tech.md 5.2, 5.5, 6.2 i 9).
/// Petlja iz testa radi ono što će raditi SagaRunner: izvršava odluke, a pozive odgovara lažni učesnik.
/// </summary>
[Trait("Zadatak", "4.1")]
public sealed class SagaDeciderTests
{
    internal const int SlotSeconds = 60;

    // db.md 10: tekući slot je 29957040, pa je s0 = 29957041.
    internal const long CurrentSlot = 29957040;
    internal const long S0 = CurrentSlot + 1;

    internal const string DroneId = "z0-d1";
    internal const string ClosureId = "c1c1c1c1-0000-0000-0000-000000000001";

    internal static readonly string[] Route43 = ["3-2", "4-2", "4-3"];

    // Osnovni tok.

    [Fact]
    public void BasicFlowFor43FollowsRowsOneToSixOfExample()
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(NewSaga("user1", 4, 3, clock), clock, new Participant());

        // Redovi 1–4: kreirana, u obradi sa dodijeljenim dronom, tri rezervisana para, naplata.
        var wait = run.UntilWait();
        Assert.Equal(clock.SlotStart(S0), wait.Until);
        Assert.Equal(SagaState.WaitingTakeoff, run.Saga.State);
        Assert.Equal(DroneId, run.Saga.DroneId);
        Assert.Equal(1, run.Saga.Attempt);
        Assert.Equal(S0, run.Saga.DepartureSlot);
        Assert.Equal(
            [("3-2", S0, PairState.Reserved), ("4-2", S0 + 1, PairState.Reserved), ("4-3", S0 + 2, PairState.Reserved)],
            run.Saga.Pairs.Select(pair => (pair.SectorId, pair.Slot, pair.State)));
        Assert.True(run.Saga.Charged);
        Assert.Equal(clock.UtcNow, run.Saga.DecidedAt);

        // Red 5: polijetanje na početku s0, u prozoru.
        clock.UtcNow = clock.SlotStart(S0).AddMilliseconds(300);
        Assert.Null(run.UntilWait().Until);
        Assert.Equal(SagaState.InFlight, run.Saga.State);

        // Red 6: isporuka.
        run.Signals.Add(DeliveredSignal(run.Saga.OrderId, clock));
        var done = run.UntilFinish();
        Assert.Equal(SagaState.Done, done.State);
        Assert.Equal(OrderStatus.Delivered, done.StopStatus);
        Assert.Null(done.StopReason);

        var orderId = done.OrderId;
        Assert.Equal<SagaCall>(
            [
                new CreateAndHoldCall(orderId, "user1", 4, 3, 390, ForceReject: false),
                new SetStatusCall("user1", orderId, OrderStatus.Processing),
                new AssignCall(orderId, "zone-0"),
                new ReserveCall(orderId, DroneId, 1, "3-2", S0, null),
                new ReserveCall(orderId, DroneId, 1, "4-2", S0 + 1, null),
                new ReserveCall(orderId, DroneId, 1, "4-3", S0 + 2, null),
                new ChargeCall("user1", orderId, S0),
                new ConfirmEntryCall(orderId, "3-2", S0),
                new ConfirmEntryCall(orderId, "4-2", S0 + 1),
                new ConfirmEntryCall(orderId, "4-3", S0 + 2),
                new SetStatusCall("user1", orderId, OrderStatus.InFlight),
                new SetStatusCall("user1", orderId, OrderStatus.Delivered),
            ],
            run.Calls.Where(call => call is not TakeOffCall));

        var takeOff = Assert.Single(run.Calls.OfType<TakeOffCall>());
        Assert.Equal((orderId, "zone-0", S0), (takeOff.OrderId, takeOff.ZoneId, takeOff.DepartureSlot));
        Assert.Equal(Route43, takeOff.Route);
        Assert.Equal(10, run.Calls.IndexOf(takeOff));

        Assert.Equal(
            [
                SagaState.Creating, SagaState.Assigning, SagaState.Reserving, SagaState.Charging,
                SagaState.WaitingTakeoff, SagaState.TakingOff, SagaState.InFlight, SagaState.Done,
            ],
            run.States);
    }

    // Rezervacija (tech.md 5.2).

    [Fact]
    public void TakenOnSecondPairReleasesAttemptInReverseOrderAndStartsAttemptTwoOneSlotLater()
    {
        var clock = ClockInSlot(CurrentSlot);
        var participant = new Participant();
        participant.ReserveAnswers.Enqueue(ReserveOutcome.Reserved);
        participant.ReserveAnswers.Enqueue(ReserveOutcome.Taken);
        var saga = NewSaga("user1", 4, 3, clock) with { ReserveDelayMs = 50 };
        var run = new Run(saga, clock, participant);

        run.UntilWait();

        var orderId = saga.OrderId;
        Assert.Equal<SagaCall>(
            [
                new ReserveCall(orderId, DroneId, 1, "3-2", S0, null),
                new ReserveCall(orderId, DroneId, 1, "4-2", S0 + 1, 50),
                new ReleaseSlotCall(orderId, 1, "4-3", S0 + 2),
                new ReleaseSlotCall(orderId, 1, "4-2", S0 + 1),
                new ReleaseSlotCall(orderId, 1, "3-2", S0),
                new ReserveCall(orderId, DroneId, 2, "3-2", S0 + 1, null),
                new ReserveCall(orderId, DroneId, 2, "4-2", S0 + 2, 50),
                new ReserveCall(orderId, DroneId, 2, "4-3", S0 + 3, 50),
            ],
            run.Calls.Where(call => call is ReserveCall or ReleaseSlotCall));

        var failed = Assert.Single(run.Saga.FailedAttempts);
        Assert.Equal((1, "4-2", S0 + 1, ReserveOutcome.Taken, (string?)null),
            (failed.Attempt, failed.SectorId, failed.Slot, failed.Cause, failed.ClosureId));
        Assert.Equal(2, run.Saga.Attempt);
        Assert.Equal(S0 + 1, run.Saga.DepartureSlot);
        Assert.Equal(SagaState.WaitingTakeoff, run.Saga.State);
        Assert.Equal(1, run.States.Count(state => state == SagaState.Charging));
    }

    [Fact]
    public void StartOfS0DuringReservationStartsNewAttempt()
    {
        var clock = ClockInSlot(CurrentSlot);
        var saga = NewSaga("user1", 4, 3, clock);
        var run = new Run(saga, clock, new Participant());

        // Prvi par je rezervisan, a zatim počinje s0, npr. zbog pada replike.
        run.Steps(decision => decision is SagaDecision.Call { Request: ReserveCall { Slot: S0 + 1 } });
        clock.UtcNow = clock.SlotStart(S0).AddSeconds(1);

        var next = SagaDecider.Next(run.Saga, run.Signals, clock);
        var save = Assert.IsType<SagaDecision.Save>(next);
        var failed = Assert.Single(save.Saga.FailedAttempts);
        Assert.Equal((1, "4-2", S0 + 1, ReserveOutcome.SlotStarted), (failed.Attempt, failed.SectorId, failed.Slot, failed.Cause));

        run.UntilWait();
        Assert.Equal(2, run.Saga.Attempt);
        Assert.Equal(S0 + 1, run.Saga.DepartureSlot);
        Assert.Equal(SagaState.WaitingTakeoff, run.Saga.State);
        Assert.Equal(
            ["4-3", "4-2", "3-2"],
            run.Calls.OfType<ReleaseSlotCall>().Select(call => call.SectorId));
    }

    [Fact]
    public void ThreeFailedAttemptsGiveCompensatingWithNoSlot()
    {
        var clock = ClockInSlot(CurrentSlot);
        var participant = new Participant();
        participant.ReserveAnswers.Enqueue(ReserveOutcome.Taken);
        participant.ReserveAnswers.Enqueue(ReserveOutcome.Reserved);
        participant.ReserveAnswers.Enqueue(ReserveOutcome.Closed);
        participant.ReserveAnswers.Enqueue(ReserveOutcome.Reserved);
        participant.ReserveAnswers.Enqueue(ReserveOutcome.Reserved);
        participant.ReserveAnswers.Enqueue(ReserveOutcome.AlreadyReleased);
        var run = new Run(NewSaga("user1", 4, 3, clock), clock, participant);

        run.UntilState(SagaState.Compensating);

        var saga = run.Saga;
        Assert.Equal(SagaState.Compensating, saga.State);
        Assert.Equal(OrderStatus.Rejected, saga.StopStatus);
        Assert.Equal(StopReason.NoSlot, saga.StopReason);
        Assert.Equal(clock.UtcNow, saga.DecidedAt);
        Assert.Equal(3, saga.Attempt);
        Assert.All(saga.Pairs, pair => Assert.Equal(PairState.Released, pair.State));
        Assert.Equal(
            [
                (1, "3-2", S0, ReserveOutcome.Taken, (string?)null),
                (2, "4-2", S0 + 2, ReserveOutcome.Closed, ClosureId),
                (3, "4-3", S0 + 4, ReserveOutcome.AlreadyReleased, null),
            ],
            saga.FailedAttempts.Select(failed => (failed.Attempt, failed.SectorId, failed.Slot, failed.Cause, failed.ClosureId)));
        Assert.DoesNotContain(run.Calls, call => call is ChargeCall);
    }

    [Fact]
    public void NewAttemptStartsAfterCurrentSlotWhenTimeHasPassed()
    {
        var clock = ClockInSlot(CurrentSlot);
        var participant = new Participant();
        participant.ReserveAnswers.Enqueue(ReserveOutcome.Taken);
        var run = new Run(NewSaga("user1", 4, 3, clock), clock, participant);

        run.Steps(decision => decision is SagaDecision.Call { Request: ReleaseSlotCall });
        clock.UtcNow = clock.SlotStart(S0 + 5).AddSeconds(10);
        run.UntilWait();

        Assert.Equal(2, run.Saga.Attempt);
        Assert.Equal(S0 + 6, run.Saga.DepartureSlot);
    }

    [Fact]
    public void DepartureDelaySlotsMovesFirstAttempt()
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(NewSaga("user1", 4, 3, clock) with { DepartureDelaySlots = 4 }, clock, new Participant());

        run.UntilWait();

        Assert.Equal(S0 + 4, run.Saga.DepartureSlot);
    }

    // FailStep 1–4 (tech.md 9).

    [Fact]
    public void FailStep1SendsForceRejectAndEndsRejectedWithoutCompensation()
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(NewSaga("user1", 4, 3, clock) with { FailStep = 1 }, clock, new Participant());

        var done = run.UntilFinish();

        var call = Assert.IsType<CreateAndHoldCall>(Assert.Single(run.Calls));
        Assert.True(call.ForceReject);
        Assert.Equal((SagaState.Done, OrderStatus.Rejected, StopReason.TestFailure), (done.State, done.StopStatus, done.StopReason));
        Assert.Equal(clock.UtcNow, done.DecidedAt);
        Assert.Equal([SagaState.Creating, SagaState.Done], run.States);
    }

    [Fact]
    public void FailStep2StopsAfterProcessingWithoutAssign()
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(NewSaga("user1", 4, 3, clock) with { FailStep = 2 }, clock, new Participant());

        run.UntilState(SagaState.Compensating);

        Assert.Equal(
            [typeof(CreateAndHoldCall), typeof(SetStatusCall)],
            run.Calls.Select(call => call.GetType()));
        AssertRejectedWithTestFailure(run.Saga, clock);
        Assert.Null(run.Saga.DroneId);
    }

    [Fact]
    public void FailStep3ReservesAllButLastPairAndDoesNotStartNewAttempt()
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(NewSaga("user1", 4, 3, clock) with { FailStep = 3 }, clock, new Participant());

        run.UntilState(SagaState.Compensating);

        Assert.Equal(["3-2", "4-2"], run.Calls.OfType<ReserveCall>().Select(call => call.SectorId));
        Assert.DoesNotContain(run.Calls, call => call is ReleaseSlotCall or ChargeCall);
        AssertRejectedWithTestFailure(run.Saga, clock);
        Assert.Equal(1, run.Saga.Attempt);
        Assert.Empty(run.Saga.FailedAttempts);
        Assert.Equal(
            [PairState.Reserved, PairState.Reserved, PairState.Pending],
            run.Saga.Pairs.Select(pair => pair.State));
    }

    [Fact]
    public void FailStep4StopsWithoutCharge()
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(NewSaga("user1", 4, 3, clock) with { FailStep = 4 }, clock, new Participant());

        run.UntilState(SagaState.Compensating);

        Assert.Equal(3, run.Calls.OfType<ReserveCall>().Count());
        Assert.DoesNotContain(run.Calls, call => call is ChargeCall);
        AssertRejectedWithTestFailure(run.Saga, clock);
        Assert.False(run.Saga.Charged);
    }

    // Odbijanje u koracima 1 i 2.

    [Fact]
    public void NoFundsEndsDoneRejectedWithInsufficientFundsWithoutCompensation()
    {
        var clock = ClockInSlot(CurrentSlot);
        var participant = new Participant { CreateAndHold = CreateAndHoldOutcome.NoFunds };
        var run = new Run(NewSaga("user0", 4, 3, clock), clock, participant);

        var done = run.UntilFinish();

        Assert.IsType<CreateAndHoldCall>(Assert.Single(run.Calls));
        Assert.Equal((SagaState.Done, OrderStatus.Rejected, StopReason.InsufficientFunds), (done.State, done.StopStatus, done.StopReason));
        Assert.Equal(clock.UtcNow, done.DecidedAt);
        Assert.Equal([SagaState.Creating, SagaState.Done], run.States);
    }

    [Fact]
    public void NoDroneGivesCompensatingWithNoDrone()
    {
        var clock = ClockInSlot(CurrentSlot);
        var participant = new Participant { Assign = AssignOutcome.NoDrone };
        var run = new Run(NewSaga("user1", 4, 3, clock), clock, participant);

        run.UntilState(SagaState.Compensating);

        Assert.Equal((SagaState.Compensating, OrderStatus.Rejected, StopReason.NoDrone),
            (run.Saga.State, run.Saga.StopStatus, run.Saga.StopReason));
        Assert.Equal(clock.UtcNow, run.Saga.DecidedAt);
    }

    // Polijetanje (tech.md 6.2).

    [Fact]
    public void BeforeS0NextWaitsUntilStartOfS0()
    {
        var clock = ClockInSlot(CurrentSlot);
        var saga = Charged(clock);

        clock.UtcNow = clock.SlotStart(S0).AddMilliseconds(-1);
        var wait = Assert.IsType<SagaDecision.Wait>(SagaDecider.Next(saga, [], clock));
        Assert.Equal(clock.SlotStart(S0), wait.Until);

        clock.UtcNow = clock.SlotStart(S0);
        var begin = Assert.IsType<SagaDecision.BeginTakeoff>(SagaDecider.Next(saga, [], clock));
        Assert.Equal(SagaState.TakingOff, begin.Saga.State);
    }

    [Fact]
    public void AfterTakeoffWindowCompensatesWithMissedDepartureWithoutTakeOff()
    {
        var clock = ClockInSlot(CurrentSlot);
        var saga = Charged(clock);

        // Prozor je prvih 25 % slota: 15 s za T = 60 s.
        clock.UtcNow = clock.SlotStart(S0).AddSeconds(15);
        var save = Assert.IsType<SagaDecision.Save>(SagaDecider.Next(saga, [], clock));

        Assert.Equal((SagaState.Compensating, OrderStatus.Cancelled, StopReason.MissedDeparture),
            (save.Saga.State, save.Saga.StopStatus, save.Saga.StopReason));
        Assert.Equal(saga.DecidedAt, save.Saga.DecidedAt);
    }

    [Fact]
    public void TakeOffTooLateCompensatesWithMissedDeparture()
    {
        var clock = ClockInSlot(CurrentSlot);
        var participant = new Participant { TakeOff = TakeOffOutcome.TooLate };
        var run = new Run(Charged(clock), clock, participant);
        clock.UtcNow = clock.SlotStart(S0).AddSeconds(1);

        run.UntilState(SagaState.Compensating);

        Assert.Equal((SagaState.Compensating, OrderStatus.Cancelled, StopReason.MissedDeparture),
            (run.Saga.State, run.Saga.StopStatus, run.Saga.StopReason));
        Assert.DoesNotContain(run.Calls, call => call is SetStatusCall);
    }

    [Fact]
    public void ConfirmEntryClosedCompensatesWithStormWithoutTakeOff()
    {
        var clock = ClockInSlot(CurrentSlot);
        var participant = new Participant();
        participant.ConfirmEntryAnswers.Enqueue(ConfirmEntryOutcome.Open);
        participant.ConfirmEntryAnswers.Enqueue(ConfirmEntryOutcome.Closed);
        var run = new Run(Charged(clock), clock, participant);
        clock.UtcNow = clock.SlotStart(S0).AddSeconds(1);

        run.UntilState(SagaState.Compensating);

        Assert.Equal((SagaState.Compensating, OrderStatus.Cancelled, StopReason.Storm),
            (run.Saga.State, run.Saga.StopStatus, run.Saga.StopReason));
        Assert.Equal(ClosureId, run.Saga.StormClosureId);
        Assert.Equal(["3-2", "4-2"], run.Calls.OfType<ConfirmEntryCall>().Select(call => call.SectorId));
        Assert.Equal(new ReleaseDroneCall(run.Saga.OrderId, "zone-0") { StormClosureId = ClosureId }, run.Calls[^1]);
        Assert.DoesNotContain(run.Calls, call => call is TakeOffCall);
    }

    [Fact]
    public void ConfirmEntryClosedAfterPivotContinuesToInFlight()
    {
        // TakingOff ponovljen poslije pada: TakeOff je ranije uspio, a oluja je u međuvremenu zatvorila par 2.
        var clock = ClockInSlot(CurrentSlot);
        var participant = new Participant { ReleaseDrone = DroneReleaseOutcome.NotAllowed };
        participant.ConfirmEntryAnswers.Enqueue(ConfirmEntryOutcome.Open);
        participant.ConfirmEntryAnswers.Enqueue(ConfirmEntryOutcome.Closed);
        var run = new Run(Charged(clock), clock, participant);
        clock.UtcNow = clock.SlotStart(S0).AddSeconds(1);

        Assert.Null(run.UntilWait().Until);

        Assert.Equal(SagaState.InFlight, run.Saga.State);
        Assert.Null(run.Saga.StopStatus);
        Assert.Equal(
            [typeof(ConfirmEntryCall), typeof(ConfirmEntryCall), typeof(ReleaseDroneCall), typeof(SetStatusCall)],
            run.Calls.Select(call => call.GetType()));
        Assert.Equal(new SetStatusCall("user1", run.Saga.OrderId, OrderStatus.InFlight), run.Calls[^1]);
    }

    // Nemogući ishodi (tech.md 5.5).

    public static TheoryData<SagaState, SagaCall, Enum> ImpossibleOutcomes()
    {
        var saga = NewSaga("user1", 4, 3, ClockInSlot(CurrentSlot));
        var orderId = saga.OrderId;
        return new TheoryData<SagaState, SagaCall, Enum>
        {
            { SagaState.TakingOff, new ConfirmEntryCall(orderId, "3-2", S0), ConfirmEntryOutcome.NotReserved },
            { SagaState.Charging, new ChargeCall("user1", orderId, S0), ChargeOutcome.NotProcessing },
            { SagaState.Creating, new CreateAndHoldCall(orderId, "user1", 4, 3, 390, false), CreateAndHoldOutcome.AlreadyFinished },
            { SagaState.Assigning, new SetStatusCall("user1", orderId, OrderStatus.Processing), SetStatusOutcome.NotAllowed },
            { SagaState.Assigning, new AssignCall(orderId, "zone-0"), AssignOutcome.AlreadyReleased },
            { SagaState.TakingOff, new TakeOffCall(orderId, "zone-0", Route43, S0), TakeOffOutcome.NotAssigned },
            { SagaState.TakingOff, new SetStatusCall("user1", orderId, OrderStatus.InFlight), SetStatusOutcome.NotFound },
            { SagaState.InFlight, new SetStatusCall("user1", orderId, OrderStatus.Delivered), SetStatusOutcome.NotAllowed },
        };
    }

    [Theory]
    [MemberData(nameof(ImpossibleOutcomes))]
    public void ImpossibleOutcomeDoesNotChangeSaga(SagaState state, SagaCall call, Enum outcome)
    {
        var clock = ClockInSlot(CurrentSlot);
        var saga = Charged(clock) with { State = state };

        var decision = SagaDecider.Apply(saga, call, new SagaCallResult(outcome), clock);

        var unexpected = Assert.IsType<SagaDecision.Unexpected>(decision);
        Assert.Contains(outcome.ToString(), unexpected.Problem);
    }

    [Fact]
    public void OutcomeOfOtherCallThrows()
    {
        var clock = ClockInSlot(CurrentSlot);
        var saga = Charged(clock);

        Assert.Throws<ArgumentException>(() => SagaDecider.Apply(
            saga, new ChargeCall("user1", saga.OrderId, S0), new SagaCallResult(ReserveOutcome.Reserved), clock));
    }

    // Isporuka.

    [Fact]
    public void InFlightWaitsUntilDeliveredSignalOfThisOrder()
    {
        var clock = ClockInSlot(S0);
        var saga = Charged(clock) with { State = SagaState.InFlight };

        Assert.Equal(new SagaDecision.Wait(null), SagaDecider.Next(saga, [], clock));
        Assert.Equal(new SagaDecision.Wait(null), SagaDecider.Next(saga, [DeliveredSignal("other", clock)], clock));

        var call = Assert.IsType<SagaDecision.Call>(SagaDecider.Next(saga, [DeliveredSignal(saga.OrderId, clock)], clock));
        Assert.Equal(new SetStatusCall("user1", saga.OrderId, OrderStatus.Delivered), call.Request);

        var finish = Assert.IsType<SagaDecision.Finish>(
            SagaDecider.Apply(saga, call.Request, new SagaCallResult(SetStatusOutcome.Ok), clock));
        Assert.Equal((SagaState.Done, OrderStatus.Delivered), (finish.Saga.State, finish.Saga.StopStatus));
    }

    // Prelazi.

    [Fact]
    public void EveryTransitionMadeInTheseScenariosIsAllowed()
    {
        // Run provjerava svaki prelaz; ovdje se samo prolaze svi tokovi iz ovog testa zajedno.
        var transitions = new HashSet<(SagaState, SagaState)>();
        foreach (var run in AllRuns())
        {
            foreach (var (from, to) in run.States.Zip(run.States.Skip(1)))
            {
                Assert.True(SagaTransitions.IsAllowed(from, to), $"{from} → {to}");
                transitions.Add((from, to));
            }
        }

        Assert.Contains((SagaState.Reserving, SagaState.Reserving), transitions);
        Assert.Contains((SagaState.TakingOff, SagaState.Compensating), transitions);
    }

    private static IEnumerable<Run> AllRuns()
    {
        var participants = new List<Participant>
        {
            new(),
            new() { CreateAndHold = CreateAndHoldOutcome.NoFunds },
            new() { Assign = AssignOutcome.NoDrone },
            new() { TakeOff = TakeOffOutcome.TooLate },
        };
        var failing = new Participant();
        foreach (var outcome in Enumerable.Repeat(ReserveOutcome.Taken, 3))
            failing.ReserveAnswers.Enqueue(outcome);
        participants.Add(failing);
        var closed = new Participant();
        closed.ConfirmEntryAnswers.Enqueue(ConfirmEntryOutcome.Closed);
        participants.Add(closed);
        var afterPivot = new Participant { ReleaseDrone = DroneReleaseOutcome.NotAllowed };
        afterPivot.ConfirmEntryAnswers.Enqueue(ConfirmEntryOutcome.Closed);
        participants.Add(afterPivot);

        var sagas = new List<(Participant, int?)>();
        sagas.AddRange(participants.Select(participant => (participant, (int?)null)));
        sagas.AddRange(Enumerable.Range(1, 4).Select(step => (new Participant(), (int?)step)));

        foreach (var (participant, failStep) in sagas)
        {
            var clock = ClockInSlot(CurrentSlot);
            var run = new Run(NewSaga("user1", 4, 3, clock) with { FailStep = failStep }, clock, participant);
            if (run.UntilWaitOrFinish() is SagaDecision.Wait { Until: { } until })
            {
                clock.UtcNow = until.AddMilliseconds(100);
                run.UntilWaitOrFinish();
            }

            if (run.Saga.State == SagaState.InFlight)
            {
                run.Signals.Add(DeliveredSignal(run.Saga.OrderId, clock));
                run.UntilWaitOrFinish();
            }

            yield return run;
        }
    }

    // Pomoćno.

    private static void AssertRejectedWithTestFailure(Saga saga, FakeSlotClock clock)
    {
        Assert.Equal((SagaState.Compensating, OrderStatus.Rejected, StopReason.TestFailure), (saga.State, saga.StopStatus, saga.StopReason));
        Assert.Equal(clock.UtcNow, saga.DecidedAt);
    }

    internal static FakeSlotClock ClockInSlot(long slot)
    {
        var math = new SystemSlotClock(SlotSeconds, 25);
        return new FakeSlotClock(SlotSeconds, math.SlotStart(slot).AddSeconds(20));
    }

    internal static Saga NewSaga(string userId, int x, int y, ISlotClock clock)
    {
        var plan = RoutePlanner.Plan(new Sector(x, y)).Plan!;
        return new Saga
        {
            OrderId = Keys.OrderId(userId, "key-" + userId),
            UserId = userId,
            DestX = x,
            DestY = y,
            Route = plan.SectorIds(),
            PriceCents = plan.PriceCents,
            State = SagaState.Creating,
            Pairs = [],
            FailedAttempts = [],
            CreatedAt = clock.UtcNow,
            UpdatedAt = clock.UtcNow,
        };
    }

    /// <summary>Saga u WaitingTakeoff, sa rezervisanim parovima za s0 i naplatom, kao poslije reda 4 iz db.md 10.</summary>
    internal static Saga Charged(FakeSlotClock clock)
    {
        var run = new Run(NewSaga("user1", 4, 3, clock), clock, new Participant());
        run.UntilWait();
        Assert.Equal(SagaState.WaitingTakeoff, run.Saga.State);
        return run.Saga;
    }

    internal static Signal DeliveredSignal(string orderId, ISlotClock clock) => new()
    {
        Type = SignalType.Flight,
        At = clock.UtcNow,
        Flight = new DroneEvent { OrderId = orderId, Type = DroneEventType.Delivered },
    };

    /// <summary>Lažni učesnici: podrazumijevano sve uspijeva, a redovi daju ishode redom.</summary>
    internal sealed class Participant
    {
        public CreateAndHoldOutcome CreateAndHold { get; init; } = CreateAndHoldOutcome.Held;

        public AssignOutcome Assign { get; init; } = AssignOutcome.Assigned;

        public TakeOffOutcome TakeOff { get; init; } = TakeOffOutcome.Ok;

        public DroneReleaseOutcome ReleaseDrone { get; init; } = DroneReleaseOutcome.Ok;

        public RefundChargeOutcome RefundCharge { get; init; } = RefundChargeOutcome.Ok;

        public FinishUnflownOutcome FinishUnflown { get; init; } = FinishUnflownOutcome.Ok;

        public AbortOutcome Abort { get; init; } = AbortOutcome.Aborted;

        public int AbortK { get; init; } = 1;

        public StormRefundOutcome StormRefund { get; init; } = StormRefundOutcome.Ok;

        public Queue<ReserveOutcome> ReserveAnswers { get; } = new();

        public Queue<ConfirmEntryOutcome> ConfirmEntryAnswers { get; } = new();

        public SagaCallResult Answer(SagaCall call) => call switch
        {
            CreateAndHoldCall { ForceReject: true } => new SagaCallResult(CreateAndHoldOutcome.TestFailure),
            CreateAndHoldCall => new SagaCallResult(CreateAndHold),
            SetStatusCall => new SagaCallResult(SetStatusOutcome.Ok),
            AssignCall => new SagaCallResult(Assign) { DroneId = Assign == AssignOutcome.Assigned ? DroneId : null },
            ReserveCall => Closable(ReserveAnswers.TryDequeue(out var reserve) ? reserve : ReserveOutcome.Reserved),
            ReleaseSlotCall => new SagaCallResult(SlotReleaseOutcome.Ok),
            ChargeCall => new SagaCallResult(ChargeOutcome.Charged),
            ConfirmEntryCall => Closable(ConfirmEntryAnswers.TryDequeue(out var confirm) ? confirm : ConfirmEntryOutcome.Open),
            TakeOffCall => new SagaCallResult(TakeOff),
            ReleaseDroneCall => new SagaCallResult(ReleaseDrone),
            RefundChargeCall => new SagaCallResult(RefundCharge),
            FinishUnflownCall => new SagaCallResult(FinishUnflown),
            AbortCall => new SagaCallResult(Abort) { AbortK = Abort == AbortOutcome.Aborted ? AbortK : null },
            StormRefundCall => new SagaCallResult(StormRefund),
            _ => throw new ArgumentOutOfRangeException(nameof(call), call, "Nepoznat poziv."),
        };

        private static SagaCallResult Closable(Enum outcome) => new(outcome)
        {
            ClosureId = outcome is ReserveOutcome.Closed or ConfirmEntryOutcome.Closed ? ClosureId : null,
        };
    }

    /// <summary>
    /// Izvršava odluke kao SagaRunner, bez čekanja: bilježi pozive i stanja, i provjerava da je svaki
    /// prelaz dozvoljen.
    /// </summary>
    internal sealed class Run(Saga saga, FakeSlotClock clock, Participant participant)
    {
        private const int MaxSteps = 200;

        public Saga Saga { get; private set; } = saga;

        public List<Signal> Signals { get; } = [];

        public List<SagaCall> Calls { get; } = [];

        public List<SagaState> States { get; } = [saga.State];

        public SagaDecision.Wait UntilWait() => Assert.IsType<SagaDecision.Wait>(UntilWaitOrFinish());

        public Saga UntilFinish() => Assert.IsType<SagaDecision.Finish>(UntilWaitOrFinish()).Saga;

        /// <summary>Izvršava odluke dok saga ne bude upisana u stanju <paramref name="state"/>.</summary>
        public void UntilState(SagaState state) => Steps(_ => Saga.State == state);

        public SagaDecision UntilWaitOrFinish() =>
            Steps(decision => decision is SagaDecision.Wait or SagaDecision.Finish or SagaDecision.Unexpected);

        /// <summary>Izvršava odluke dok jedna ne ispuni <paramref name="stop"/>; tu odluku vraća neizvršenu, osim Finish.</summary>
        public SagaDecision Steps(Func<SagaDecision, bool> stop)
        {
            var decision = SagaDecider.Next(Saga, Signals, clock);
            for (var step = 0; step < MaxSteps; step++)
            {
                if (stop(decision))
                {
                    if (decision is SagaDecision.Finish finish)
                        SetSaga(finish.Saga);
                    return decision;
                }

                switch (decision)
                {
                    case SagaDecision.Save save:
                        SetSaga(save.Saga);
                        decision = SagaDecider.Next(Saga, Signals, clock);
                        break;

                    case SagaDecision.BeginTakeoff begin:
                        SetSaga(begin.Saga);
                        decision = SagaDecider.Next(Saga, Signals, clock);
                        break;

                    case SagaDecision.Call call:
                        Calls.Add(call.Request);
                        decision = SagaDecider.Apply(Saga, call.Request, participant.Answer(call.Request), clock);
                        break;

                    default:
                        throw new InvalidOperationException($"Neočekivana odluka {decision}.");
                }
            }

            throw new InvalidOperationException($"Saga nije stala poslije {MaxSteps} koraka.");
        }

        private void SetSaga(Saga next)
        {
            if (next.State != Saga.State || next.State == SagaState.Reserving && next.Attempt != Saga.Attempt)
            {
                Assert.True(SagaTransitions.IsAllowed(Saga.State, next.State), $"{Saga.State} → {next.State}");
                States.Add(next.State);
            }

            Assert.Equal(Saga.OrderId, next.OrderId);
            Saga = next;
        }
    }
}
