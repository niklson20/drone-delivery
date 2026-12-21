using System.Collections.Concurrent;
using System.Diagnostics;
using Domain;
using Xunit;

namespace Tests;

/// <summary>
/// SagaRunner nad <see cref="InMemorySagaStore"/>, sa lažnim učesnicima i lažnim satom (zadatak 4.2,
/// tech.md 5.1 i 5.5). Lažni sat stoji, pa saga čeka polijetanje dok ga test ne pomjeri u prozor za s0.
/// </summary>
[Trait("Zadatak", "4.2")]
public sealed class SagaRunnerTests
{
    private const int SlotSeconds = 60;

    // db.md 10: tekući slot je 29957040, pa je s0 = 29957041.
    private const long CurrentSlot = 29957040;
    private const long S0 = CurrentSlot + 1;

    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    // Stanje prije poziva.

    [Fact]
    public async Task StateIsSavedBeforeEveryCall()
    {
        var fixture = new Fixture();
        var saga = fixture.AddSaga(1);

        // Taken na drugom paru: pokušaj 1 se oslobađa, pa počinje pokušaj 2 (tech.md 5.2).
        fixture.Participants.Answer = call =>
            call is ReserveCall { Attempt: 1, SectorId: "4-2" } ? new SagaCallResult(ReserveOutcome.Taken) : null;

        var seen = new ConcurrentQueue<(SagaCall Call, Saga Stored)>();
        fixture.Participants.Before = (call, _) =>
        {
            seen.Enqueue((call, fixture.Store.Get(FakeSagaParticipants.OrderIdOf(call))));
            return Task.CompletedTask;
        };

        await using (var running = fixture.Start())
            await fixture.RunToDone(running, [saga]);

        Assert.Equal(fixture.Participants.Calls.Length, seen.Count);
        Assert.Contains(seen, entry => entry.Call is ReleaseSlotCall);

        foreach (var (call, stored) in seen)
        {
            switch (call)
            {
                case CreateAndHoldCall:
                    Assert.Equal(SagaState.Creating, stored.State);
                    break;

                case SetStatusCall { Status: OrderStatus.Processing } or AssignCall:
                    Assert.Equal(SagaState.Assigning, stored.State);
                    break;

                case ReserveCall reserve:
                    Assert.Equal(SagaState.Reserving, stored.State);
                    Assert.Equal(reserve.Attempt, stored.Attempt);
                    Assert.Contains(stored.Pairs, pair =>
                        (pair.SectorId, pair.Slot, pair.State) == (reserve.SectorId, reserve.Slot, PairState.Pending));

                    // Svi parovi pokušaja su upisani kao Pending prije prvog Reserve (tech.md 5.5).
                    if (reserve.SectorId == saga.Route[0])
                        Assert.All(stored.Pairs, pair => Assert.Equal(PairState.Pending, pair.State));
                    Assert.Equal(saga.Route.Length, stored.Pairs.Length);
                    break;

                case ReleaseSlotCall release:
                    Assert.Equal(SagaState.Reserving, stored.State);
                    Assert.Contains(stored.FailedAttempts, failed => failed.Attempt == release.Attempt);
                    Assert.Contains(stored.Pairs, pair =>
                        (pair.SectorId, pair.Slot) == (release.SectorId, release.Slot) && pair.State != PairState.Released);
                    break;

                case ChargeCall:
                    Assert.Equal(SagaState.Charging, stored.State);
                    break;

                case ConfirmEntryCall or TakeOffCall or SetStatusCall { Status: OrderStatus.InFlight }:
                    Assert.Equal(SagaState.TakingOff, stored.State);
                    break;

                case SetStatusCall { Status: OrderStatus.Delivered }:
                    Assert.Equal(SagaState.InFlight, stored.State);
                    break;

                default:
                    Assert.Fail($"Neočekivan poziv {call}.");
                    break;
            }
        }
    }

    // Nepoznat ishod.

    [Fact]
    public async Task TimeoutThenSuccessRepeatsSameArgumentsWithEffectOfOneCall()
    {
        var fixture = new Fixture();
        var saga = fixture.AddSaga(1);

        // Prvi Charge se izvrši, ali odgovor ne stigne. OrderService je idempotentan po txId (db.md 4).
        var ledger = new ConcurrentDictionary<string, bool>();
        var charges = 0;
        fixture.Participants.Before = (call, _) =>
        {
            if (call is ChargeCall charge)
            {
                ledger.TryAdd(Keys.ChargeTxId(charge.OrderId), true);
                if (Interlocked.Increment(ref charges) == 1)
                    throw new TimeoutException("Odgovor nije stigao.");
            }

            return Task.CompletedTask;
        };

        var waitingSaves = 0;
        fixture.Store.Saved += stored =>
        {
            if (stored.State == SagaState.WaitingTakeoff)
                Interlocked.Increment(ref waitingSaves);
        };

        await using (var running = fixture.Start())
            await Eventually(() => fixture.Store.Get(saga.OrderId).State == SagaState.WaitingTakeoff, "saga čeka polijetanje");

        var calls = fixture.Participants.Calls.OfType<ChargeCall>().ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal(calls[0], calls[1]);
        Assert.Equal(new ChargeCall("user1", saga.OrderId, S0), calls[0]);
        Assert.Single(ledger);

        var stored = fixture.Store.Get(saga.OrderId);
        Assert.True(stored.Charged);
        Assert.Equal(fixture.Clock.UtcNow, stored.DecidedAt);
        Assert.Equal(1, waitingSaves);

        var failure = Assert.Single(fixture.Log.Failures);
        Assert.Equal((saga.OrderId, 1, false), (failure.OrderId, failure.Failures, failure.IsError));
        Assert.Equal(calls[0], failure.Call);
        Assert.IsType<TimeoutException>(failure.Exception);
        Assert.Equal(SagaState.Charging, failure.Saga?.State);
    }

    [Fact]
    public async Task RetryIntervalsGrowFrom200Ms()
    {
        var fixture = new Fixture();
        var saga = fixture.AddSaga(1);

        var clock = Stopwatch.StartNew();
        var times = new ConcurrentQueue<double>();
        var failures = 0;
        fixture.Participants.Before = (call, _) =>
        {
            if (call is AssignCall)
            {
                times.Enqueue(clock.Elapsed.TotalMilliseconds);
                if (Interlocked.Increment(ref failures) <= 4)
                    throw new TimeoutException("Odgovor nije stigao.");
            }

            return Task.CompletedTask;
        };

        await using (var running = fixture.Start())
            await Eventually(() => fixture.Store.Get(saga.OrderId).State == SagaState.WaitingTakeoff, "saga čeka polijetanje");

        var at = times.ToArray();
        Assert.Equal(5, at.Length);

        // 200 ms, 400 ms, 800 ms i 1,6 s, uz ±20 %; gornja granica dozvoljava i trajanje prolaza.
        double[] expected = [200, 400, 800, 1600];
        for (var i = 0; i < expected.Length; i++)
            Assert.InRange(at[i + 1] - at[i], expected[i] * 0.8 - 20, expected[i] * 1.2 + 300);

        Assert.Equal([1, 2, 3, 4], fixture.Log.Failures.Select(failure => failure.Failures));
        Assert.All(fixture.Log.Failures, failure => Assert.False(failure.IsError));
    }

    [Fact]
    public void RetryDelayGrowsToTwoSecondsWithJitter()
    {
        var random = new Random(42);
        double[] expected = [200, 400, 800, 1600, 2000, 2000, 2000];
        for (var failures = 1; failures <= 30; failures++)
        {
            var baseMs = expected[Math.Min(failures, expected.Length) - 1];
            var samples = Enumerable.Range(0, 500).Select(_ => SagaRunner.RetryDelay(failures, random).TotalMilliseconds).ToArray();

            Assert.All(samples, ms => Assert.InRange(ms, baseMs * 0.8, baseMs * 1.2));
            Assert.True(samples.Min() < baseMs * 0.9 && samples.Max() > baseMs * 1.1, $"pomak za {failures}. neuspjeh");
        }
    }

    // Nedostupan servis.

    [Fact]
    public async Task SagaWhoseServiceDoesNotAnswerDoesNotHoldOthers()
    {
        var fixture = new Fixture();
        var silent = fixture.AddSaga(0);
        var failing = fixture.AddSaga(1);
        var others = Enumerable.Range(2, 20).Select(fixture.AddSaga).ToArray();

        // Jedan učesnik ne odgovara nikad, a drugi stalno baca TimeoutException.
        fixture.Participants.Before = async (call, cancellationToken) =>
        {
            var orderId = FakeSagaParticipants.OrderIdOf(call);
            if (orderId == silent.OrderId)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            if (orderId == failing.OrderId)
                throw new TimeoutException("Odgovor nije stigao.");
        };

        await using (var running = fixture.Start())
            await fixture.RunToDone(running, others);

        Assert.All(others, saga => Assert.Equal(OrderStatus.Delivered, fixture.Store.Get(saga.OrderId).StopStatus));
        foreach (var stuck in new[] { silent, failing })
        {
            Assert.Equal(SagaState.Creating, fixture.Store.Get(stuck.OrderId).State);
            Assert.True(fixture.Store.IsActive(stuck.OrderId));
        }

        Assert.Contains(fixture.Log.Failures, failure => failure.OrderId == failing.OrderId);
    }

    // Paralelno izvršavanje.

    [Fact]
    public async Task AtMostSixteenSagasRunAtOnceAndNoSagaHasTwoTasks()
    {
        var fixture = new Fixture();
        var sagas = Enumerable.Range(0, 40).Select(fixture.AddSaga).ToArray();

        // Svaki poziv i svaka operacija nad store-om traju, pa bi se preklapanje vidjelo.
        var probe = new Probe();
        fixture.Participants.Before = (call, cancellationToken) =>
            probe.AroundAsync(FakeSagaParticipants.OrderIdOf(call), TimeSpan.FromMilliseconds(20), cancellationToken);
        fixture.Store.BeforeOperation = (orderId, cancellationToken) =>
            probe.AroundAsync(orderId, TimeSpan.FromMilliseconds(2), cancellationToken);

        // Kratak otkucaj: petlja često prolazi kroz sage koje već imaju zadatak.
        await using (var running = fixture.Start(TimeSpan.FromMilliseconds(10)))
            await fixture.RunToDone(running, sagas);

        Assert.Equal(SagaRunner.MaxParallelSagas, probe.MaxSagas);
        Assert.Equal(1, probe.MaxPerSaga);
    }

    // Failover.

    [Fact]
    public async Task NewRunnerOverSameStoreContinuesEachSagaFromLastSavedState()
    {
        var fixture = new Fixture();
        var charging = Enumerable.Range(0, 5).Select(fixture.AddSaga).ToArray();
        var reserving = Enumerable.Range(5, 5).Select(fixture.AddSaga).ToArray();
        var reservingIds = reserving.Select(saga => saga.OrderId).ToHashSet();

        // Prva primarna replika zastane: prvih pet saga u Charge, ostale na drugom paru.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Participants.Before = (call, cancellationToken) =>
            call is ChargeCall || call is ReserveCall { SectorId: "4-2" } reserve && reservingIds.Contains(reserve.OrderId)
                ? gate.Task.WaitAsync(cancellationToken)
                : Task.CompletedTask;

        await using var first = fixture.Start();
        await Eventually(
            () => fixture.Participants.Calls.Count(call =>
                call is ChargeCall || call is ReserveCall { SectorId: "4-2" } reserve && reservingIds.Contains(reserve.OrderId)) == 10,
            "sve sage su zastale");
        var firstCharges = fixture.Participants.Calls.OfType<ChargeCall>().ToDictionary(call => call.OrderId);
        await first.StopAsync();

        Assert.All(charging, saga => Assert.Equal(SagaState.Charging, fixture.Store.Get(saga.OrderId).State));
        Assert.All(reserving, saga => Assert.Equal(
            [PairState.Reserved, PairState.Pending, PairState.Pending],
            fixture.Store.Get(saga.OrderId).Pairs.Select(pair => pair.State)));

        // Nova primarna replika: novi SagaRunner nad istim store-om.
        fixture.Participants.ClearCalls();
        gate.SetResult();
        await using (var second = fixture.Start())
        {
            await Eventually(
                () => charging.Concat(reserving).All(saga => fixture.Store.Get(saga.OrderId).State == SagaState.WaitingTakeoff),
                "sve sage čekaju polijetanje");

            foreach (var saga in charging)
                Assert.Equal<SagaCall>([firstCharges[saga.OrderId]], fixture.Participants.CallsOf(saga.OrderId));

            foreach (var saga in reserving)
            {
                Assert.Equal<SagaCall>(
                    [
                        new ReserveCall(saga.OrderId, FakeSagaParticipants.DroneId, 1, "4-2", S0 + 1, null),
                        new ReserveCall(saga.OrderId, FakeSagaParticipants.DroneId, 1, "4-3", S0 + 2, null),
                        new ChargeCall("user1", saga.OrderId, S0),
                    ],
                    fixture.Participants.CallsOf(saga.OrderId));
            }

            await fixture.RunToDone(second, charging.Concat(reserving));
        }
    }

    // Buđenje.

    [Fact]
    public async Task SignalWakesLoopWithoutWaitingForTick()
    {
        var fixture = new Fixture();
        var woken = fixture.AddSaga(0);
        var notWoken = fixture.AddSaga(1);

        // Otkucaj od sat vremena: petlja radi samo kada je probudi Wake.
        await using var running = fixture.Start(TimeSpan.FromHours(1));
        await fixture.TakeOff(running, [woken, notWoken]);

        fixture.Deliver(woken);
        running.Runner.Wake();
        await Eventually(() => !fixture.Store.IsActive(woken.OrderId), "probuđena saga je završena", TimeSpan.FromSeconds(2));
        Assert.Equal(SagaState.Done, fixture.Store.Get(woken.OrderId).State);

        // Signal bez buđenja čeka otkucaj.
        fixture.Deliver(notWoken);
        await Task.Delay(500);
        Assert.Equal(SagaState.InFlight, fixture.Store.Get(notWoken.OrderId).State);

        running.Runner.Wake();
        await Eventually(() => !fixture.Store.IsActive(notWoken.OrderId), "saga je završena", TimeSpan.FromSeconds(2));

        // Nova saga, kao poslije Start.
        var started = fixture.AddSaga(2);
        running.Runner.Wake();
        await Eventually(
            () => fixture.Store.Get(started.OrderId).State == SagaState.WaitingTakeoff, "nova saga čeka polijetanje", TimeSpan.FromSeconds(2));
    }

    // Pomoćno.

    private static async Task Eventually(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var limit = timeout ?? Deadline;
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed > limit)
                Assert.Fail($"Za {limit.TotalSeconds} s nije ispunjeno: {what}.");
            await Task.Delay(10);
        }
    }

    private sealed class Fixture
    {
        public FakeSlotClock Clock { get; } =
            new(SlotSeconds, new SystemSlotClock(SlotSeconds, 25).SlotStart(CurrentSlot).AddSeconds(20));

        public InMemorySagaStore Store { get; } = new();

        public FakeSagaParticipants Participants { get; } = new();

        public RecordingSagaLog Log { get; } = new();

        /// <summary>Nova saga korisnika user1 za (4, 3), u Creating, upisana kao poslije Start.</summary>
        public Saga AddSaga(int number)
        {
            var plan = RoutePlanner.Plan(new Sector(4, 3)).Plan!;
            var saga = new Saga
            {
                OrderId = Keys.OrderId("user1", $"key-{number}"),
                UserId = "user1",
                DestX = 4,
                DestY = 3,
                Route = plan.SectorIds(),
                PriceCents = plan.PriceCents,
                State = SagaState.Creating,
                Pairs = [],
                FailedAttempts = [],
                CreatedAt = Clock.UtcNow,
                UpdatedAt = Clock.UtcNow,
            };

            Store.Add(saga);
            return saga;
        }

        public Running Start(TimeSpan? tick = null) =>
            new(new SagaRunner(Store, Participants, Clock, Log, tick ?? Tick));

        /// <summary>Čeka da sage stignu do polijetanja, pa pomjera sat u prozor njihovog s0 i čeka let.</summary>
        public async Task TakeOff(Running running, IEnumerable<Saga> sagas)
        {
            var ids = sagas.Select(saga => saga.OrderId).ToArray();
            await Eventually(() => ids.All(id => Store.Get(id).State == SagaState.WaitingTakeoff), "sage čekaju polijetanje");

            // Sve sage polaze u istom s0; poslije neuspjelog pokušaja to nije prvi s0.
            var s0 = Assert.Single(ids.Select(id => Store.Get(id).DepartureSlot).Distinct())!.Value;
            Clock.UtcNow = Clock.SlotStart(s0).AddMilliseconds(300);
            running.Runner.Wake();
            await Eventually(() => ids.All(id => Store.Get(id).State == SagaState.InFlight), "sage su u letu");
        }

        /// <summary>Vodi sage do isporuke: polijetanje, signal Delivered za svaku, pa Done.</summary>
        public async Task RunToDone(Running running, IEnumerable<Saga> sagas)
        {
            var list = sagas.ToArray();
            await TakeOff(running, list);

            foreach (var saga in list)
                Deliver(saga);
            running.Runner.Wake();

            await Eventually(
                () => list.All(saga => Store.Get(saga.OrderId).State == SagaState.Done && !Store.IsActive(saga.OrderId)),
                "sage su isporučene");
            Assert.All(list, saga => Assert.Equal(0, Store.SignalCount(saga.OrderId)));
            Assert.Empty(Log.UnexpectedProblems);
        }

        /// <summary>Signal Delivered, kao poslije NotifyFlight iz DroneService-a.</summary>
        public void Deliver(Saga saga) => Store.AddSignal(Keys.DeliveredSignalKey(saga.OrderId), saga.OrderId, new Signal
        {
            Type = SignalType.Flight,
            At = Clock.UtcNow,
            Flight = new DroneEvent { OrderId = saga.OrderId, Type = DroneEventType.Delivered },
        });
    }

    /// <summary>Petlja pokrenuta kao RunAsync na primarnoj replici.</summary>
    private sealed class Running : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _task;

        public Running(SagaRunner runner)
        {
            Runner = runner;
            _task = runner.RunAsync(_stop.Token);
        }

        public SagaRunner Runner { get; }

        /// <summary>Zaustavlja petlju, kao kada replika prestane da bude primarna, i čeka da se završi.</summary>
        public async Task StopAsync()
        {
            if (!_stop.IsCancellationRequested)
                _stop.Cancel();

            await _task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            _stop.Dispose();
        }
    }

    /// <summary>Broji sage koje su istovremeno u pozivu ili operaciji nad store-om.</summary>
    private sealed class Probe
    {
        private readonly Dictionary<string, int> _inside = [];

        public int MaxSagas { get; private set; }

        public int MaxPerSaga { get; private set; }

        public async Task AroundAsync(string orderId, TimeSpan duration, CancellationToken cancellationToken)
        {
            lock (_inside)
            {
                var count = _inside.GetValueOrDefault(orderId) + 1;
                _inside[orderId] = count;
                MaxPerSaga = Math.Max(MaxPerSaga, count);
                MaxSagas = Math.Max(MaxSagas, _inside.Count);
            }

            try
            {
                await Task.Delay(duration, cancellationToken);
            }
            finally
            {
                lock (_inside)
                {
                    if (--_inside[orderId] == 0)
                        _inside.Remove(orderId);
                }
            }
        }
    }

    private sealed class RecordingSagaLog : ISagaLog
    {
        private readonly ConcurrentQueue<Failure> _failures = new();
        private readonly ConcurrentQueue<string> _unexpected = new();

        public Failure[] Failures => _failures.ToArray();

        public string[] UnexpectedProblems => _unexpected.ToArray();

        public void StateSaved(Saga saga)
        {
        }

        public void StepFailed(string orderId, Saga? saga, SagaCall? call, int failures, bool isError, Exception exception) =>
            _failures.Enqueue(new Failure(orderId, saga, call, failures, isError, exception));

        public void Unexpected(string orderId, Saga? saga, string problem) => _unexpected.Enqueue(problem);

        public void LoopFailed(Exception exception) => _unexpected.Enqueue(exception.Message);

        public sealed record Failure(string OrderId, Saga? Saga, SagaCall? Call, int Failures, bool IsError, Exception Exception);
    }
}
