using System.Collections.Concurrent;
using System.Diagnostics;
using Domain;
using Xunit;
using static Tests.SagaDeciderTests;

namespace Tests;

/// <summary>
/// Oluja u SagaDecider-u (zadatak 6.2, tech.md 7, db.md 7): tabela „Obrada u sagi" i StormReturning.
/// Tokovi idu kroz petlju iz <see cref="SagaDeciderTests"/>, a nepoznat ishod kroz SagaRunner nad
/// <see cref="InMemorySagaStore"/>. Ruta je (3, 2), (4, 2), (4, 3), sa polaskom u s0.
/// </summary>
[Trait("Zadatak", "6.2")]
public sealed class SagaStormTests
{
    private const string OtherClosureId = "c2c2c2c2-0000-0000-0000-000000000002";

    // Prije polijetanja.

    public static TheoryData<SagaState> StatesWithPairsBeforeTakeoff() =>
        new(SagaState.Reserving, SagaState.Charging, SagaState.WaitingTakeoff);

    [Theory]
    [MemberData(nameof(StatesWithPairsBeforeTakeoff))]
    public void StormBeforeTakeoffCompensatesWithStorm(SagaState state)
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(NewSaga("user1", 4, 3, clock), clock, new Participant());
        run.UntilState(state);
        run.Signals.Add(StormSignal(run.Saga, 2, clock));

        var next = SagaDecider.Next(run.Saga, run.Signals, clock);
        if (state == SagaState.Charging)
        {
            // Oluja čeka ishod Charge, pa kreće iz WaitingTakeoff, sa povratom novca (db.md 7).
            Assert.IsType<ChargeCall>(Assert.IsType<SagaDecision.Call>(next).Request);
        }
        else
        {
            var stopped = Assert.IsType<SagaDecision.Save>(next).Saga;
            Assert.Equal((SagaState.Compensating, OrderStatus.Cancelled, StopReason.Storm, ClosureId),
                (stopped.State, stopped.StopStatus, stopped.StopReason, stopped.StormClosureId));
        }

        var done = run.UntilFinish();

        var id = done.OrderId;
        Assert.Equal((SagaState.Done, OrderStatus.Cancelled, StopReason.Storm, ClosureId),
            (done.State, done.StopStatus, done.StopReason, done.StormClosureId));
        SagaCall[] refund = state == SagaState.Reserving ? [] : [new RefundChargeCall("user1", id)];
        Assert.Equal<SagaCall>(
            [
                .. refund,
                new ReleaseSlotCall(id, 1, "4-3", S0 + 2),
                new ReleaseSlotCall(id, 1, "4-2", S0 + 1),
                new ReleaseSlotCall(id, 1, "3-2", S0),
                new ReleaseDroneCall(id, "zone-0"),
                new FinishUnflownCall("user1", id, 4, 3, 390, OrderStatus.Cancelled, StopReason.Storm, null),
            ],
            run.Calls.SkipWhile(call => call is not (RefundChargeCall or ReleaseSlotCall)));
        Assert.DoesNotContain(SagaState.TakingOff, run.States);
    }

    public static TheoryData<SagaState> StatesWithoutPairs() => new(SagaState.Creating, SagaState.Assigning);

    [Theory]
    [MemberData(nameof(StatesWithoutPairs))]
    public void StormBeforeReservationIsIgnoredBecauseNoPairIsHeld(SagaState state)
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(NewSaga("user1", 4, 3, clock), clock, new Participant());
        run.UntilState(state);
        Assert.Empty(run.Saga.Pairs);
        var signal = StormSignal(run.Saga.OrderId, 0, "4-2", S0 + 1, clock);

        Assert.Equal(SagaDecider.Next(run.Saga, [], clock), SagaDecider.Next(run.Saga, [signal], clock));
    }

    [Fact]
    public void StormForReservedPairDuringReservationStopsSaga()
    {
        // Prvi par je Reserved, a drugi još Pending: obavještenje važi za oba (tech.md 7).
        var clock = ClockInSlot(CurrentSlot);
        var run = new Run(NewSaga("user1", 4, 3, clock), clock, new Participant());
        run.Steps(_ => run.Saga.Pairs.Any(pair => pair.State == PairState.Reserved));
        Assert.Equal([PairState.Reserved, PairState.Pending, PairState.Pending], run.Saga.Pairs.Select(pair => pair.State));

        foreach (var pair in new[] { 0, 1 })
        {
            var save = Assert.IsType<SagaDecision.Save>(SagaDecider.Next(run.Saga, [StormSignal(run.Saga, pair, clock)], clock));
            Assert.Equal((SagaState.Compensating, StopReason.Storm, CompensationStep.ReleaseSlots),
                (save.Saga.State, save.Saga.StopReason, save.Saga.CompensationStep));
        }
    }

    [Fact]
    public void StormAtStartOfS0PreventsTakeoff()
    {
        // Ista odluka se ponavlja u transakciji koja upisuje TakingOff (tech.md 6.2).
        var clock = ClockInSlot(CurrentSlot);
        var saga = Charged(clock);
        clock.UtcNow = clock.SlotStart(S0).AddMilliseconds(300);

        Assert.IsType<SagaDecision.BeginTakeoff>(SagaDecider.Next(saga, [], clock));
        var save = Assert.IsType<SagaDecision.Save>(SagaDecider.Next(saga, [StormSignal(saga, 1, clock)], clock));
        Assert.Equal(StopReason.Storm, save.Saga.StopReason);
    }

    // Više signala: važi najraniji At, a uz isti At otkazivanje (db.md 7).

    [Theory]
    [InlineData(-1, StopReason.UserCancelled)]
    [InlineData(0, StopReason.UserCancelled)]
    [InlineData(1, StopReason.Storm)]
    public void EarliestOfCancelAndStormGivesReason(int cancelOffsetMs, StopReason expected)
    {
        var clock = ClockInSlot(CurrentSlot);
        var saga = Charged(clock);
        var storm = StormSignal(saga, 1, clock);
        var cancel = new Signal { Type = SignalType.Cancel, At = storm.At.AddMilliseconds(cancelOffsetMs), IdempotencyKey = "cancel-key" };

        foreach (var signals in new Signal[][] { [storm, cancel], [cancel, storm] })
        {
            var stopped = Assert.IsType<SagaDecision.Save>(SagaDecider.Next(saga, signals, clock)).Saga;
            Assert.Equal((OrderStatus.Cancelled, expected), (stopped.StopStatus, stopped.StopReason));
            Assert.Equal(expected == StopReason.Storm ? ClosureId : null, stopped.StormClosureId);
        }
    }

    [Theory]
    [InlineData(SagaState.WaitingTakeoff)]
    [InlineData(SagaState.InFlight)]
    public void EarliestStormForHeldPairGivesClosureId(SagaState state)
    {
        var clock = ClockInSlot(CurrentSlot);
        var saga = Charged(clock) with { State = state };
        var first = StormSignal(saga, 2, clock);
        var second = StormSignal(saga, 1, clock, OtherClosureId) with { At = first.At.AddMilliseconds(1) };
        // Najranije, ali za par koji saga ne drži.
        var ignored = StormSignal(saga.OrderId, 1, "0-0", S0, clock, OtherClosureId) with { At = first.At.AddMilliseconds(-1) };

        var stopped = Assert.IsType<SagaDecision.Save>(SagaDecider.Next(saga, [ignored, second, first], clock)).Saga;

        Assert.Equal(ClosureId, stopped.StormClosureId);
    }

    // Zanemarena obavještenja.

    public static TheoryData<SagaState, string> IgnoredNotices()
    {
        var data = new TheoryData<SagaState, string>();
        foreach (var state in new[] { SagaState.Reserving, SagaState.WaitingTakeoff, SagaState.InFlight })
        {
            foreach (var kind in new[] { "attempt", "sector", "slot", "released", "order" })
                data.Add(state, kind);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(IgnoredNotices))]
    public void NoticeForPairThatSagaDoesNotHoldIsIgnored(SagaState state, string kind)
    {
        var clock = ClockInSlot(CurrentSlot);
        var charged = Charged(clock);

        // Drugi pokušaj, pa Attempt = 1 znači raniji pokušaj sa istim sektorom i slotom.
        var saga = charged with
        {
            State = state,
            Attempt = 2,
            Pairs = kind == "released"
                ? [.. charged.Pairs.Select((pair, i) => i == 1 ? pair with { State = PairState.Released } : pair)]
                : charged.Pairs,
        };
        var signal = kind switch
        {
            "attempt" => StormSignal(saga.OrderId, 1, "4-2", S0 + 1, clock),
            "sector" => StormSignal(saga.OrderId, 2, "2-3", S0 + 1, clock),
            "slot" => StormSignal(saga.OrderId, 2, "4-2", S0 + 2, clock),
            "released" => StormSignal(saga.OrderId, 2, "4-2", S0 + 1, clock),
            _ => StormSignal("other", 2, "4-2", S0 + 1, clock),
        };

        Assert.Equal(SagaDecider.Next(saga, [], clock), SagaDecider.Next(saga, [signal], clock));
    }

    [Fact]
    public void NoticeForEarlierAttemptDoesNotStopLaterAttempt()
    {
        var clock = ClockInSlot(CurrentSlot);
        var participant = new Participant();
        participant.ReserveAnswers.Enqueue(ReserveOutcome.Reserved);
        participant.ReserveAnswers.Enqueue(ReserveOutcome.Taken);
        var run = new Run(NewSaga("user1", 4, 3, clock), clock, participant);
        run.Steps(_ => run.Saga.Attempt == 2);

        // (4, 2) u s0 + 1 iz pokušaja 1; u pokušaju 2 saga taj sektor drži slot kasnije.
        run.Signals.Add(StormSignal(run.Saga.OrderId, 1, "4-2", S0 + 1, clock));
        run.UntilWait();

        Assert.Equal((SagaState.WaitingTakeoff, 2), (run.Saga.State, run.Saga.Attempt));
    }

    // TakingOff: odluka čeka ishod polijetanja.

    [Fact]
    public void StormInTakingOffWithSuccessfulTakeOffIsHandledInFlight()
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = InTakingOff(clock, new Participant());
        run.Signals.Add(StormSignal(run.Saga, 2, clock));

        Assert.IsType<ConfirmEntryCall>(Assert.IsType<SagaDecision.Call>(SagaDecider.Next(run.Saga, run.Signals, clock)).Request);
        var done = run.UntilFinish();

        Assert.Equal(
            [SagaState.WaitingTakeoff, SagaState.TakingOff, SagaState.InFlight, SagaState.StormReturning, SagaState.Done],
            run.States);
        AssertRefunded(done, 1);
    }

    [Fact]
    public void StormInTakingOffWithClosedPairAndReleasedDroneCompensates()
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = InTakingOff(clock, ClosedOnSecondPair(DroneReleaseOutcome.Ok));
        run.Signals.Add(StormSignal(run.Saga, 1, clock));

        var done = run.UntilFinish();

        Assert.Equal([SagaState.WaitingTakeoff, SagaState.TakingOff, SagaState.Compensating, SagaState.Done], run.States);
        Assert.Equal((OrderStatus.Cancelled, StopReason.Storm, ClosureId), (done.StopStatus, done.StopReason, done.StormClosureId));
        Assert.Contains(new RefundChargeCall("user1", done.OrderId), run.Calls);
        Assert.DoesNotContain(run.Calls, call => call is TakeOffCall or AbortCall or StormRefundCall);
    }

    [Fact]
    public void StormInTakingOffAfterPivotIsHandledInFlight()
    {
        // TakingOff ponovljen poslije pada: ConfirmEntry vraća Closed, a Release drona NotAllowed.
        var clock = ClockInSlot(CurrentSlot);
        var run = InTakingOff(clock, ClosedOnSecondPair(DroneReleaseOutcome.NotAllowed));
        run.Signals.Add(StormSignal(run.Saga, 1, clock));

        var done = run.UntilFinish();

        Assert.Equal(
            [SagaState.WaitingTakeoff, SagaState.TakingOff, SagaState.InFlight, SagaState.StormReturning, SagaState.Done],
            run.States);
        Assert.DoesNotContain(run.Calls, call => call is TakeOffCall or RefundChargeCall or FinishUnflownCall);
        AssertRefunded(done, 1);
    }

    [Fact]
    public void StormInTakingOffWithTooLateTakeOffEndsAsMissedDeparture()
    {
        var clock = ClockInSlot(CurrentSlot);
        var run = InTakingOff(clock, new Participant { TakeOff = TakeOffOutcome.TooLate });
        run.Signals.Add(StormSignal(run.Saga, 2, clock));

        var done = run.UntilFinish();

        Assert.Equal((OrderStatus.Cancelled, StopReason.MissedDeparture), (done.StopStatus, done.StopReason));
        Assert.Null(done.StormClosureId);
    }

    // U letu i StormReturning.

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public void StormReturningAbortsReleasesPairsAfterKInReverseOrderAndRefunds(int k, bool abortedByDrone)
    {
        // Oba signala, obavještenje i događaj Aborted, vode istim putem.
        var clock = ClockInSlot(S0);
        var run = InFlight(clock, new Participant { AbortK = k });
        run.Signals.Add(abortedByDrone ? AbortedSignal(run.Saga.OrderId, k, ClosureId, clock) : StormSignal(run.Saga, 2, clock));

        var entered = Assert.IsType<SagaDecision.Save>(SagaDecider.Next(run.Saga, run.Signals, clock)).Saga;
        Assert.Equal((SagaState.StormReturning, OrderStatus.Refunded, StopReason.Storm, ClosureId),
            (entered.State, entered.StopStatus, entered.StopReason, entered.StormClosureId));
        Assert.Null(entered.AbortK);

        var done = run.UntilFinish();

        var id = done.OrderId;
        Assert.Equal<SagaCall>(
            [
                new AbortCall(id, "zone-0", ClosureId),
                .. Enumerable.Range(k, 3 - k).Reverse().Select(i => new ReleaseSlotCall(id, 1, Route43[i], S0 + i)),
                new StormRefundCall("user1", id),
            ],
            run.Calls);
        Assert.Equal([SagaState.InFlight, SagaState.StormReturning, SagaState.Done], run.States);
        AssertRefunded(done, k);
    }

    [Fact]
    public void AlreadyDeliveredEndsDeliveredWithoutRefund()
    {
        var clock = ClockInSlot(S0);
        var run = InFlight(clock, new Participant { Abort = AbortOutcome.AlreadyDelivered });
        run.Signals.Add(StormSignal(run.Saga, 2, clock));

        var done = run.UntilFinish();

        Assert.Equal<SagaCall>(
            [
                new AbortCall(done.OrderId, "zone-0", ClosureId),
                new SetStatusCall("user1", done.OrderId, OrderStatus.Delivered),
            ],
            run.Calls);
        Assert.Equal((SagaState.Done, OrderStatus.Delivered), (done.State, done.StopStatus));
        Assert.Null(done.StopReason);
        Assert.Null(done.StormClosureId);
        Assert.Null(done.AbortK);
        Assert.All(done.Pairs, pair => Assert.Equal(PairState.Reserved, pair.State));
    }

    [Fact]
    public void DeliveredSignalWinsOverStormInFlight()
    {
        var clock = ClockInSlot(S0);
        var run = InFlight(clock, new Participant());
        run.Signals.Add(StormSignal(run.Saga, 2, clock));
        run.Signals.Add(DeliveredSignal(run.Saga.OrderId, clock));

        var done = run.UntilFinish();

        Assert.Equal(OrderStatus.Delivered, done.StopStatus);
        Assert.Equal(new SetStatusCall("user1", done.OrderId, OrderStatus.Delivered), Assert.Single(run.Calls));
    }

    [Fact]
    public void AbortedSignalGivesClosureIdFromEventAndOnlyForThisOrder()
    {
        var clock = ClockInSlot(S0);
        var saga = InFlight(clock, new Participant()).Saga;

        Assert.Equal(new SagaDecision.Wait(null), SagaDecider.Next(saga, [AbortedSignal("other", 1, ClosureId, clock)], clock));

        var signals = new[] { StormSignal(saga, 2, clock), AbortedSignal(saga.OrderId, 1, OtherClosureId, clock) };
        Assert.Equal(OtherClosureId, Assert.IsType<SagaDecision.Save>(SagaDecider.Next(saga, signals, clock)).Saga.StormClosureId);
    }

    // Stanja u kojima se obavještenje zanemaruje.

    [Fact]
    public void StormInStormReturningCompensatingAndDoneIsIgnored()
    {
        var clock = ClockInSlot(S0);
        var flying = InFlight(clock, new Participant());
        flying.Signals.Add(StormSignal(flying.Saga, 2, clock));
        flying.UntilState(SagaState.StormReturning);

        var compensating = new Run(Charged(ClockInSlot(CurrentSlot)), clock, new Participant());
        compensating.Signals.Add(new Signal { Type = SignalType.Cancel, At = clock.UtcNow, IdempotencyKey = "cancel-key" });
        compensating.UntilState(SagaState.Compensating);

        foreach (var saga in new[] { flying.Saga, compensating.Saga, flying.Saga with { State = SagaState.Done } })
        {
            var other = StormSignal(saga, 1, clock, OtherClosureId);
            Assert.Equal(SagaDecider.Next(saga, [], clock), SagaDecider.Next(saga, [other], clock));
        }

        compensating.Signals.Add(StormSignal(compensating.Saga, 1, clock));
        var done = compensating.UntilFinish();
        Assert.Equal((OrderStatus.Cancelled, StopReason.UserCancelled), (done.StopStatus, done.StopReason));
        Assert.Null(done.StormClosureId);
    }

    // Nemogući ishodi (tech.md 5.5).

    [Fact]
    public void ImpossibleOutcomesInStormReturningDoNotMoveSaga()
    {
        var clock = ClockInSlot(S0);
        var saga = InFlight(clock, new Participant()).Saga with
        {
            State = SagaState.StormReturning,
            StopStatus = OrderStatus.Refunded,
            StopReason = StopReason.Storm,
            StormClosureId = ClosureId,
        };
        var abort = new AbortCall(saga.OrderId, "zone-0", ClosureId);

        foreach (var (call, outcome) in new (SagaCall, Enum)[]
                 {
                     (abort, AbortOutcome.NotFound),
                     (new StormRefundCall("user1", saga.OrderId), StormRefundOutcome.NotAllowed),
                     (new SetStatusCall("user1", saga.OrderId, OrderStatus.Delivered), SetStatusOutcome.NotAllowed),
                 })
        {
            var unexpected = Assert.IsType<SagaDecision.Unexpected>(SagaDecider.Apply(saga, call, new SagaCallResult(outcome), clock));
            Assert.Contains(outcome.ToString(), unexpected.Problem);
        }

        foreach (var k in new int?[] { null, 0, 4 })
        {
            Assert.Throws<ArgumentException>(() =>
                SagaDecider.Apply(saga, abort, new SagaCallResult(AbortOutcome.Aborted) { AbortK = k }, clock));
        }
    }

    // Nepoznat ishod: isti korak se ponavlja od upisanog stanja.

    [Fact]
    public async Task UnknownOutcomeInStormReturningRepeatsSameCall()
    {
        var clock = ClockInSlot(S0);
        var store = new InMemorySagaStore();
        var saga = InFlight(clock, new Participant()).Saga;
        store.Add(saga);
        store.AddSignal(Keys.StormSignalKey(saga.OrderId, ClosureId), saga.OrderId, StormSignal(saga, 2, clock));

        // Prvi poziv sa istim argumentima se izvrši, ali odgovor ne stigne.
        var failed = new ConcurrentDictionary<SagaCall, bool>();
        var participants = new FakeSagaParticipants
        {
            Before = (call, _) => failed.TryAdd(call, true) ? throw new TimeoutException() : Task.CompletedTask,
        };
        var log = new RecordingSagaLog();
        var runner = new SagaRunner(store, participants, clock, log, TimeSpan.FromMilliseconds(50));

        using var stop = new CancellationTokenSource();
        var loop = runner.RunAsync(stop.Token);
        var elapsed = Stopwatch.StartNew();
        while (store.IsActive(saga.OrderId) && elapsed.Elapsed < TimeSpan.FromSeconds(20))
            await Task.Delay(20);
        stop.Cancel();
        await loop;

        var id = saga.OrderId;
        SagaCall[] once =
        [
            new AbortCall(id, "zone-0", ClosureId),
            new ReleaseSlotCall(id, 1, "4-3", S0 + 2),
            new ReleaseSlotCall(id, 1, "4-2", S0 + 1),
            new StormRefundCall("user1", id),
        ];
        Assert.Equal(once.SelectMany(call => new[] { call, call }), participants.Calls);
        AssertRefunded(store.Get(id), 1);
        Assert.Equal(0, store.SignalCount(id));
        Assert.Empty(log.Problems);
    }

    // Pomoćno.

    private static void AssertRefunded(Saga done, int k)
    {
        Assert.Equal((SagaState.Done, OrderStatus.Refunded, StopReason.Storm, ClosureId, k),
            (done.State, done.StopStatus, done.StopReason, done.StormClosureId, done.AbortK));
        Assert.Equal(
            done.Pairs.Select((_, i) => i < k ? PairState.Reserved : PairState.Released),
            done.Pairs.Select(pair => pair.State));
    }

    private static Participant ClosedOnSecondPair(DroneReleaseOutcome releaseDrone)
    {
        var participant = new Participant { ReleaseDrone = releaseDrone };
        participant.ConfirmEntryAnswers.Enqueue(ConfirmEntryOutcome.Open);
        participant.ConfirmEntryAnswers.Enqueue(ConfirmEntryOutcome.Closed);
        return participant;
    }

    private static Run InTakingOff(FakeSlotClock clock, Participant participant)
    {
        var run = new Run(Charged(clock), clock, participant);
        clock.UtcNow = clock.SlotStart(S0).AddSeconds(1);
        run.UntilState(SagaState.TakingOff);
        return run;
    }

    /// <summary>Saga u letu, bez ranijih poziva; <paramref name="clock"/> je u slotu s0.</summary>
    private static Run InFlight(FakeSlotClock clock, Participant participant) =>
        new(Charged(ClockInSlot(CurrentSlot)) with { State = SagaState.InFlight }, clock, participant);

    /// <summary>Obavještenje za par sage sa indeksom <paramref name="pair"/>, za tekući pokušaj.</summary>
    private static Signal StormSignal(Saga saga, int pair, ISlotClock clock, string closureId = ClosureId) =>
        StormSignal(saga.OrderId, saga.Attempt, saga.Pairs[pair].SectorId, saga.Pairs[pair].Slot, clock, closureId);

    private static Signal StormSignal(
        string orderId, int attempt, string sectorId, long slot, ISlotClock clock, string closureId = ClosureId) => new()
    {
        Type = SignalType.Storm,
        At = clock.UtcNow,
        Storm = new StormNotice { ClosureId = closureId, OrderId = orderId, Attempt = attempt, SectorId = sectorId, Slot = slot },
    };

    private static Signal AbortedSignal(string orderId, int k, string closureId, ISlotClock clock) => new()
    {
        Type = SignalType.Flight,
        At = clock.UtcNow,
        Flight = new DroneEvent { OrderId = orderId, Type = DroneEventType.Aborted, AbortK = k, ClosureId = closureId },
    };

    /// <summary>Bilježi samo nemoguće ishode i neuspjelo čitanje; očekivani nepoznati ishodi nisu problem.</summary>
    private sealed class RecordingSagaLog : ISagaLog
    {
        private readonly ConcurrentQueue<string> _problems = new();

        public string[] Problems => _problems.ToArray();

        public void StateSaved(Saga saga)
        {
        }

        public void StepFailed(string orderId, Saga? saga, SagaCall? call, int failures, bool isError, Exception exception)
        {
        }

        public void Unexpected(string orderId, Saga? saga, string problem) => _problems.Enqueue(problem);

        public void LoopFailed(Exception exception) => _problems.Enqueue(exception.Message);
    }
}
