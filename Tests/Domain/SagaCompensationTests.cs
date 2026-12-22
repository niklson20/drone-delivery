using System.Collections.Concurrent;
using System.Diagnostics;
using Domain;
using Xunit;
using static Tests.SagaDeciderTests;

namespace Tests;

/// <summary>
/// Kompenzacija u SagaDecider-u (zadatak 5.1, tech.md 5.3 i 9, db.md 7). Tokovi idu kroz petlju iz
/// <see cref="SagaDeciderTests"/>, a nepoznat ishod kroz SagaRunner nad <see cref="InMemorySagaStore"/>.
/// </summary>
[Trait("Zadatak", "5.1")]
public sealed class SagaCompensationTests
{
    // FailStep 1–4 (tech.md 9 i 5.3).

    public static TheoryData<int> FailSteps() => new(Enumerable.Range(Reasons.MinFailStep, Reasons.MaxFailStep));

    [Theory]
    [MemberData(nameof(FailSteps))]
    public void FailStepCompensatesExactlyWhatWasDoneInReverseOrder(int step)
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(NewSaga("user1", 4, 3, clock) with { FailStep = step }, clock, new Participant());

        var done = run.UntilFinish();

        var id = done.OrderId;
        SagaCall create = new CreateAndHoldCall(id, "user1", 4, 3, 390, ForceReject: step == 1);
        SagaCall processing = new SetStatusCall("user1", id, OrderStatus.Processing);
        SagaCall assign = new AssignCall(id, "zone-0");
        SagaCall finish = new FinishUnflownCall("user1", id, 4, 3, 390, OrderStatus.Rejected, StopReason.TestFailure, step);
        SagaCall releaseDrone = new ReleaseDroneCall(id, "zone-0");
        SagaCall[] reserve = [.. Route43.Select((sector, i) => new ReserveCall(id, DroneId, 1, sector, S0 + i, null))];
        SagaCall[] release = [.. Route43.Select((sector, i) => new ReleaseSlotCall(id, 1, sector, S0 + i))];

        SagaCall[] expected = step switch
        {
            1 => [create],
            2 => [create, processing, finish],
            3 => [create, processing, assign, reserve[0], reserve[1], release[1], release[0], releaseDrone, finish],
            _ => [create, processing, assign, .. reserve, release[2], release[1], release[0], releaseDrone, finish],
        };
        Assert.Equal(expected, run.Calls);

        Assert.Equal((SagaState.Done, OrderStatus.Rejected, StopReason.TestFailure), (done.State, done.StopStatus, done.StopReason));
        Assert.Null(done.CompensationStep);
        SagaState[] last = step == 1 ? [SagaState.Creating, SagaState.Done] : [SagaState.Compensating, SagaState.Done];
        Assert.Equal(last, run.States.TakeLast(2));
    }

    [Fact]
    public void FailStep3ReleasesReservedPairsInReverseOrderAndDrone()
    {
        // d = 3: Reserve za parove 1 i 2, Release za parove 2 i 1, Release drona, FinishUnflown sa korakom 3.
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(NewSaga("user1", 4, 3, clock) with { FailStep = 3 }, clock, new Participant());

        var done = run.UntilFinish();

        var compensation = run.Calls.SkipWhile(call => call is not ReleaseSlotCall).ToArray();
        Assert.Equal<SagaCall>(
            [
                new ReleaseSlotCall(done.OrderId, 1, "4-2", S0 + 1),
                new ReleaseSlotCall(done.OrderId, 1, "3-2", S0),
                new ReleaseDroneCall(done.OrderId, "zone-0"),
                new FinishUnflownCall("user1", done.OrderId, 4, 3, 390, OrderStatus.Rejected, StopReason.TestFailure, 3),
            ],
            compensation);
        Assert.Equal([PairState.Released, PairState.Released, PairState.Pending], done.Pairs.Select(pair => pair.State));
    }

    // Otkazivanje (db.md 7).

    [Fact]
    public void CancelInWaitingTakeoffStartsWithRefundAndEndsCancelled()
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(Charged(clock), clock, new Participant());
        run.Signals.Add(CancelSignal(clock));

        var done = run.UntilFinish();

        var id = done.OrderId;
        Assert.Equal<SagaCall>(
            [
                new RefundChargeCall("user1", id),
                new ReleaseSlotCall(id, 1, "4-3", S0 + 2),
                new ReleaseSlotCall(id, 1, "4-2", S0 + 1),
                new ReleaseSlotCall(id, 1, "3-2", S0),
                new ReleaseDroneCall(id, "zone-0"),
                new FinishUnflownCall("user1", id, 4, 3, 390, OrderStatus.Cancelled, StopReason.UserCancelled, null),
            ],
            run.Calls);
        Assert.Equal((SagaState.Done, OrderStatus.Cancelled, StopReason.UserCancelled), (done.State, done.StopStatus, done.StopReason));
        Assert.All(done.Pairs, pair => Assert.Equal(PairState.Released, pair.State));
        Assert.Equal([SagaState.WaitingTakeoff, SagaState.Compensating, SagaState.Done], run.States);
    }

    public static TheoryData<string> CreateAndHoldOutcomes() => new("Held", "NoFunds", "FailStep1");

    [Theory]
    [MemberData(nameof(CreateAndHoldOutcomes))]
    public void CancelInCreatingWaitsForCreateAndHoldOutcome(string outcome)
    {
        // Slučaj iz provjere: CreateAndHold je poslat, OrderService je možda već upisao odbijenu narudžbu,
        // a otkazivanje stiže prije ishoda. FinishUnflown za odbijenu narudžbu vraća NotAllowed (db.md 4),
        // pa ga saga uz NoFunds i TestFailure ne smije pozvati.
        var clock = ClockInSlot(CurrentSlot);
        var participant = outcome switch
        {
            "Held" => new Participant(),
            "NoFunds" => new Participant { CreateAndHold = CreateAndHoldOutcome.NoFunds, FinishUnflown = FinishUnflownOutcome.NotAllowed },
            _ => new Participant { FinishUnflown = FinishUnflownOutcome.NotAllowed },
        };
        var saga = NewSaga("user1", 4, 3, clock) with { FailStep = outcome == "FailStep1" ? 1 : null };
        var run = new Run(saga, clock, participant);

        // Prvi CreateAndHold je poslat, ali mu ishod nije poznat; tada stiže otkazivanje.
        var create = Assert.IsType<CreateAndHoldCall>(Assert.IsType<SagaDecision.Call>(SagaDecider.Next(run.Saga, run.Signals, clock)).Request);
        run.Signals.Add(CancelSignal(clock));
        Assert.Equal(create, Assert.IsType<SagaDecision.Call>(SagaDecider.Next(run.Saga, run.Signals, clock)).Request);

        var done = run.UntilFinish();

        var id = done.OrderId;
        if (outcome == "Held")
        {
            // Release drona bez dodjele ostavlja trag (db.md 5); bez povrata novca i bez slotova.
            Assert.Equal<SagaCall>(
                [
                    create,
                    new ReleaseDroneCall(id, "zone-0"),
                    new FinishUnflownCall("user1", id, 4, 3, 390, OrderStatus.Cancelled, StopReason.UserCancelled, null),
                ],
                run.Calls);
            Assert.Equal((SagaState.Done, OrderStatus.Cancelled, StopReason.UserCancelled), (done.State, done.StopStatus, done.StopReason));
            Assert.Equal([SagaState.Creating, SagaState.Assigning, SagaState.Compensating, SagaState.Done], run.States);
        }
        else
        {
            var reason = outcome == "NoFunds" ? StopReason.InsufficientFunds : StopReason.TestFailure;
            Assert.Equal<SagaCall>([create], run.Calls);
            Assert.Equal((SagaState.Done, OrderStatus.Rejected, reason), (done.State, done.StopStatus, done.StopReason));
            Assert.Equal([SagaState.Creating, SagaState.Done], run.States);
        }
    }

    private static readonly SagaState[] BeforeTakingOff =
        [SagaState.Creating, SagaState.Assigning, SagaState.Reserving, SagaState.Charging, SagaState.WaitingTakeoff];

    public static TheoryData<SagaState> CancellableStates() => new(BeforeTakingOff);

    [Theory]
    [MemberData(nameof(CancellableStates))]
    public void CancelBeforeTakingOffLeadsToCompensating(SagaState state)
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(NewSaga("user1", 4, 3, clock), clock, new Participant());
        run.UntilState(state);
        run.Signals.Add(CancelSignal(clock));

        var next = SagaDecider.Next(run.Saga, run.Signals, clock);
        if (state is SagaState.Creating or SagaState.Charging)
        {
            // Otkazivanje čeka poznat ishod CreateAndHold ili Charge, pa kreće iz Assigning ili iz
            // WaitingTakeoff, sa povratom novca (db.md 7).
            var request = Assert.IsType<SagaDecision.Call>(next).Request;
            Assert.IsType(state == SagaState.Creating ? typeof(CreateAndHoldCall) : typeof(ChargeCall), request);
        }
        else
        {
            var save = Assert.IsType<SagaDecision.Save>(next);
            Assert.Equal((SagaState.Compensating, OrderStatus.Cancelled, StopReason.UserCancelled),
                (save.Saga.State, save.Saga.StopStatus, save.Saga.StopReason));
        }

        var done = run.UntilFinish();

        Assert.Equal((SagaState.Done, OrderStatus.Cancelled, StopReason.UserCancelled), (done.State, done.StopStatus, done.StopReason));
        Assert.Contains(SagaState.Compensating, run.States);
        Assert.DoesNotContain(SagaState.TakingOff, run.States);
        Assert.Equal(state is SagaState.Charging or SagaState.WaitingTakeoff, run.Calls.Contains(new RefundChargeCall("user1", done.OrderId)));
        Assert.Contains(new ReleaseDroneCall(done.OrderId, "zone-0"), run.Calls);
        Assert.All(done.Pairs, pair => Assert.Equal(PairState.Released, pair.State));
    }

    public static TheoryData<SagaState> StatesAfterPivot() => new(SagaState.TakingOff, SagaState.InFlight);

    [Theory]
    [MemberData(nameof(StatesAfterPivot))]
    public void CancelFromTakingOffOnIsIgnored(SagaState state)
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(Charged(clock), clock, new Participant());
        clock.UtcNow = clock.SlotStart(S0).AddSeconds(1);
        run.UntilState(state);
        run.Signals.Add(CancelSignal(clock));

        Assert.IsNotType<SagaDecision.Save>(SagaDecider.Next(run.Saga, run.Signals, clock));
        run.UntilWait();
        run.Signals.Add(DeliveredSignal(run.Saga.OrderId, clock));
        var done = run.UntilFinish();

        Assert.Equal((SagaState.Done, OrderStatus.Delivered), (done.State, done.StopStatus));
        Assert.DoesNotContain(SagaState.Compensating, run.States);
        Assert.DoesNotContain(run.Calls, call => call is RefundChargeCall or ReleaseSlotCall or FinishUnflownCall);
    }

    [Fact]
    public void CancelDuringCompensationDoesNotChangeStopStatusOrReason()
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(NewSaga("user1", 4, 3, clock), clock, new Participant { Assign = AssignOutcome.NoDrone });
        run.UntilState(SagaState.Compensating);
        run.Signals.Add(CancelSignal(clock));

        Assert.IsType<SagaDecision.Call>(SagaDecider.Next(run.Saga, run.Signals, clock));
        var done = run.UntilFinish();

        Assert.Equal((OrderStatus.Rejected, StopReason.NoDrone), (done.StopStatus, done.StopReason));
        Assert.Equal(
            new FinishUnflownCall("user1", done.OrderId, 4, 3, 390, OrderStatus.Rejected, StopReason.NoDrone, null),
            run.Calls[^1]);
    }

    // Propušten polazak (prd.md 5.5; na klasteru se ne može pouzdano izazvati, pa se provjerava ovdje).

    [Fact]
    public void MissedDepartureRefundsReleasesAndEndsCancelled()
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(Charged(clock), clock, new Participant());
        clock.UtcNow = clock.SlotStart(S0).AddSeconds(15);

        var done = run.UntilFinish();

        var id = done.OrderId;
        Assert.Equal<SagaCall>(
            [
                new RefundChargeCall("user1", id),
                new ReleaseSlotCall(id, 1, "4-3", S0 + 2),
                new ReleaseSlotCall(id, 1, "4-2", S0 + 1),
                new ReleaseSlotCall(id, 1, "3-2", S0),
                new ReleaseDroneCall(id, "zone-0"),
                new FinishUnflownCall("user1", id, 4, 3, 390, OrderStatus.Cancelled, StopReason.MissedDeparture, null),
            ],
            run.Calls);
        Assert.Equal((OrderStatus.Cancelled, StopReason.MissedDeparture), (done.StopStatus, done.StopReason));
    }

    [Fact]
    public void NoDroneAndNoSlotReleaseDroneButNoMoney()
    {
        var clock = ClockInSlot(CurrentSlot);
        var noDrone = new Run(NewSaga("user1", 4, 3, clock), clock, new Participant { Assign = AssignOutcome.NoDrone });
        var taken = new Participant();
        foreach (var outcome in Enumerable.Repeat(ReserveOutcome.Taken, MaxReserveAttempts))
            taken.ReserveAnswers.Enqueue(outcome);
        var noSlot = new Run(NewSaga("user1", 4, 3, clock), clock, taken);

        foreach (var (run, reason) in new[] { (noDrone, StopReason.NoDrone), (noSlot, StopReason.NoSlot) })
        {
            var done = run.UntilFinish();
            var id = done.OrderId;
            Assert.Equal<SagaCall>(
                [
                    new ReleaseDroneCall(id, "zone-0"),
                    new FinishUnflownCall("user1", id, 4, 3, 390, OrderStatus.Rejected, reason, null),
                ],
                run.Calls.SkipWhile(call => call is not ReleaseDroneCall));
            Assert.DoesNotContain(run.Calls, call => call is RefundChargeCall);
        }
    }

    // Ishodi kompenzacije.

    public static TheoryData<SagaCall, Enum> RefusedCompensations()
    {
        var saga = CompensatingAfterStorm();
        var id = saga.OrderId;
        return new TheoryData<SagaCall, Enum>
        {
            { new RefundChargeCall("user1", id), RefundChargeOutcome.NotAllowed },
            { new ReleaseDroneCall(id, "zone-0"), DroneReleaseOutcome.NotAllowed },
            { new FinishUnflownCall("user1", id, 4, 3, 390, OrderStatus.Cancelled, StopReason.Storm, null), FinishUnflownOutcome.NotAllowed },
        };
    }

    [Theory]
    [MemberData(nameof(RefusedCompensations))]
    public void NotAllowedInCompensationDoesNotMoveSaga(SagaCall call, Enum outcome)
    {
        var clock = ClockInSlot(CurrentSlot);
        var saga = CompensatingAfterStorm();

        var decision = SagaDecider.Apply(saga, call, new SagaCallResult(outcome), clock);

        var unexpected = Assert.IsType<SagaDecision.Unexpected>(decision);
        Assert.Contains(outcome.ToString(), unexpected.Problem);
        Assert.Contains(nameof(SagaState.Compensating), unexpected.Problem);
    }

    [Fact]
    public void RefusedRefundIsRepeatedAndNotSkipped()
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(Charged(clock), clock, new Participant { RefundCharge = RefundChargeOutcome.NotAllowed });
        run.Signals.Add(CancelSignal(clock));

        Assert.IsType<SagaDecision.Unexpected>(run.UntilWaitOrFinish());

        Assert.Equal(SagaState.Compensating, run.Saga.State);
        Assert.Equal(CompensationStep.Refund, run.Saga.CompensationStep);
        Assert.Equal(new RefundChargeCall("user1", run.Saga.OrderId), Assert.Single(run.Calls));
        Assert.Equal(new RefundChargeCall("user1", run.Saga.OrderId),
            Assert.IsType<SagaDecision.Call>(SagaDecider.Next(run.Saga, run.Signals, clock)).Request);
    }

    [Fact]
    public async Task UnknownOutcomeInEveryCompensationStepRepeatsSameStep()
    {
        var clock = ClockInSlot(CurrentSlot);
        var store = new InMemorySagaStore();
        var participants = new FakeSagaParticipants();
        var saga = NewSaga("user1", 4, 3, clock);
        store.Add(saga);

        // Prvi poziv svake vrste kompenzacije izvrši se, ali odgovor ne stigne.
        var failed = new ConcurrentDictionary<Type, bool>();
        participants.Before = (call, _) =>
            call is RefundChargeCall or ReleaseSlotCall or ReleaseDroneCall or FinishUnflownCall && failed.TryAdd(call.GetType(), true)
                ? throw new TimeoutException("Odgovor nije stigao.")
                : Task.CompletedTask;

        using var stop = new CancellationTokenSource();
        var log = new RecordingSagaLog();
        var runner = new SagaRunner(store, participants, clock, log, TimeSpan.FromMilliseconds(50));
        var running = runner.RunAsync(stop.Token);
        try
        {
            await WaitUntil(() => store.Get(saga.OrderId).State == SagaState.WaitingTakeoff);
            store.AddSignal(Keys.CancelSignalKey(saga.OrderId), saga.OrderId, CancelSignal(clock));
            runner.Wake();
            await WaitUntil(() => !store.IsActive(saga.OrderId));
        }
        finally
        {
            stop.Cancel();
            await running;
        }

        var id = saga.OrderId;
        SagaCall refund = new RefundChargeCall("user1", id);
        SagaCall release3 = new ReleaseSlotCall(id, 1, "4-3", S0 + 2);
        SagaCall drone = new ReleaseDroneCall(id, "zone-0");
        SagaCall finish = new FinishUnflownCall("user1", id, 4, 3, 390, OrderStatus.Cancelled, StopReason.UserCancelled, null);
        Assert.Equal(
            [
                refund, refund,
                release3, release3,
                new ReleaseSlotCall(id, 1, "4-2", S0 + 1),
                new ReleaseSlotCall(id, 1, "3-2", S0),
                drone, drone,
                finish, finish,
            ],
            participants.Calls.SkipWhile(call => call is not RefundChargeCall));

        var done = store.Get(id);
        Assert.Equal((SagaState.Done, OrderStatus.Cancelled, StopReason.UserCancelled), (done.State, done.StopStatus, done.StopReason));
        Assert.Equal(4, log.Failures);
        Assert.Empty(log.Problems);
    }

    // Razlozi (prd.md 5.5).

    [Fact]
    public void EverySagaThatReachesDoneHasStatusAndReasonAllowedByReasons()
    {
        var finished = 0;
        foreach (var run in AllRuns())
        {
            var done = run.Saga;
            Assert.Equal(SagaState.Done, done.State);
            Assert.NotNull(done.StopStatus);
            Assert.Null(done.CompensationStep);

            if (done.StopStatus == OrderStatus.Delivered)
                Assert.Null(done.StopReason);
            else
                Assert.True(Reasons.IsAllowed(done.StopReason!.Value, done.StopStatus.Value), $"{done.StopStatus} sa {done.StopReason}");

            foreach (var (from, to) in run.States.Zip(run.States.Skip(1)))
                Assert.True(SagaTransitions.IsAllowed(from, to), $"{from} → {to}");
            finished++;
        }

        Assert.Equal(15, finished);
    }

    /// <summary>Svi tokovi do Done: uspjeh, odbijanja, testni otkazi, otkazivanja, propušten polazak i oluja prije polijetanja.</summary>
    private static IEnumerable<Run> AllRuns()
    {
        var sagas = new List<(Participant Participant, int? FailStep, SagaState? CancelIn)>
        {
            (new Participant(), null, null),
            (new Participant { CreateAndHold = CreateAndHoldOutcome.NoFunds }, null, null),
            (new Participant { Assign = AssignOutcome.NoDrone }, null, null),
            (new Participant { TakeOff = TakeOffOutcome.TooLate }, null, null),
        };
        var taken = new Participant();
        foreach (var outcome in Enumerable.Repeat(ReserveOutcome.Taken, MaxReserveAttempts))
            taken.ReserveAnswers.Enqueue(outcome);
        sagas.Add((taken, null, null));
        var closed = new Participant();
        closed.ConfirmEntryAnswers.Enqueue(ConfirmEntryOutcome.Closed);
        sagas.Add((closed, null, null));
        sagas.AddRange(Enumerable.Range(1, 4).Select(step => (new Participant(), (int?)step, (SagaState?)null)));
        sagas.AddRange(BeforeTakingOff.Select(state => (new Participant(), (int?)null, (SagaState?)state)));

        foreach (var (participant, failStep, cancelIn) in sagas)
        {
            var clock = ClockInSlot(CurrentSlot);
            var run = new Run(NewSaga("user1", 4, 3, clock) with { FailStep = failStep }, clock, participant);
            if (cancelIn is { } state)
            {
                run.UntilState(state);
                run.Signals.Add(CancelSignal(clock));
            }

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

    private const int MaxReserveAttempts = SagaDecider.MaxReserveAttempts;

    private static Signal CancelSignal(ISlotClock clock) => new()
    {
        Type = SignalType.Cancel,
        At = clock.UtcNow,
        IdempotencyKey = "cancel-key",
    };

    /// <summary>Saga u Compensating poslije ConfirmEntry Closed i Release drona Ok, prije povrata novca.</summary>
    private static Saga CompensatingAfterStorm()
    {
        var clock = ClockInSlot(CurrentSlot);
        var closed = new Participant();
        closed.ConfirmEntryAnswers.Enqueue(ConfirmEntryOutcome.Closed);
        var run = new Run(Charged(clock), clock, closed);
        clock.UtcNow = clock.SlotStart(S0).AddSeconds(1);
        run.UntilState(SagaState.Compensating);
        Assert.Equal(CompensationStep.Refund, run.Saga.CompensationStep);
        return run.Saga;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var limit = TimeSpan.FromSeconds(20);
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed > limit)
                Assert.Fail("Uslov nije ispunjen na vrijeme.");
            await Task.Delay(20);
        }
    }

    private sealed class RecordingSagaLog : ISagaLog
    {
        private readonly ConcurrentQueue<string> _problems = new();
        private int _failures;

        public int Failures => Volatile.Read(ref _failures);

        public string[] Problems => _problems.ToArray();

        public void StateSaved(Saga saga)
        {
        }

        public void StepFailed(string orderId, Saga? saga, SagaCall? call, int failures, bool isError, Exception exception) =>
            Interlocked.Increment(ref _failures);

        public void Unexpected(string orderId, Saga? saga, string problem) => _problems.Enqueue(problem);

        public void LoopFailed(Exception exception) => _problems.Enqueue(exception.Message);
    }
}
