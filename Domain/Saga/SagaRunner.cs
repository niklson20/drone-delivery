using System.Collections.Concurrent;

namespace Domain;

/// <summary>
/// Petlja sage (tech.md 5.1 i 5.5): svakih <c>SagaTickMs</c>, i odmah poslije <see cref="Wake"/>, uzima
/// aktivne sage i pomjera ih odlukama iz <see cref="SagaDecider"/>. Stanje sage se upisuje prije svakog
/// poziva koji ono traži, a izuzetak iz poziva ili upisa je nepoznat ishod: saga ostaje u istom stanju i
/// isti korak se ponavlja sa rastućim razmakom.
/// <para>
/// Istovremeno se izvršava najviše <see cref="MaxParallelSagas"/> saga, a jedna saga ima najviše jedan
/// zadatak. Saga koja čeka razmak poslije neuspjeha ne zauzima mjesto, pa nedostupan servis ne zadržava
/// ostale sage. Razmak i broj neuspjeha su samo u memoriji: novi SagaRunner, npr. na novoj primarnoj
/// replici, nastavlja svaku sagu od posljednjeg upisanog stanja, odmah.
/// </para>
/// </summary>
public sealed class SagaRunner
{
    /// <summary>Najviše saga koje se izvršavaju istovremeno, po particiji (tech.md 5.1).</summary>
    public const int MaxParallelSagas = 16;

    /// <summary>Od ovog uzastopnog neuspjeha istog koraka svaki se upisuje u log kao greška (tech.md 5.5).</summary>
    public const int ErrorAfterFailures = 20;

    private const int FirstRetryMs = 200;
    private const int MaxRetryMs = 2000;
    private const double RetryJitter = 0.2;

    private readonly ISagaStore _store;
    private readonly ISagaParticipants _participants;
    private readonly ISlotClock _clock;
    private readonly ISagaLog _log;
    private readonly TimeSpan _tick;

    private readonly SemaphoreSlim _parallel = new(MaxParallelSagas, MaxParallelSagas);
    private readonly ConcurrentDictionary<string, Task> _running = new();
    private readonly ConcurrentDictionary<string, int> _failures = new();
    private TaskCompletionSource _wake = NewWake();

    /// <param name="tick">Razmak između prolaza kroz aktivne sage (<c>SagaTickMs</c>).</param>
    public SagaRunner(ISagaStore store, ISagaParticipants participants, ISlotClock clock, ISagaLog log, TimeSpan tick)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(participants);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(tick, TimeSpan.Zero);

        _store = store;
        _participants = participants;
        _clock = clock;
        _log = log;
        _tick = tick;
    }

    /// <summary>
    /// Budi petlju odmah, bez čekanja otkucaja. Poziva se poslije upisa nove sage ili signala (tech.md 5.5).
    /// </summary>
    public void Wake() => Volatile.Read(ref _wake).TrySetResult();

    /// <summary>
    /// Razmak prije ponavljanja koraka poslije <paramref name="failures"/> uzastopnih neuspjeha: 200 ms,
    /// 400 ms, 800 ms, 1,6 s, zatim 2 s, uz slučajni pomak od ±20 % (tech.md 5.5).
    /// </summary>
    public static TimeSpan RetryDelay(int failures, Random random)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(failures, 1);
        ArgumentNullException.ThrowIfNull(random);

        var baseMs = failures > 4 ? MaxRetryMs : Math.Min(FirstRetryMs << (failures - 1), MaxRetryMs);
        var factor = 1 + (random.NextDouble() * 2 - 1) * RetryJitter;
        return TimeSpan.FromMilliseconds(Math.Round(baseMs * factor));
    }

    /// <summary>Izvršava petlju dok <paramref name="cancellationToken"/> ne bude otkazan, pa sačeka započete sage.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // Novo buđenje se postavlja prije čitanja, pa se Wake tokom prolaza ne gubi.
                var wake = NewWake();
                Interlocked.Exchange(ref _wake, wake);

                try
                {
                    var active = await _store.GetActiveSagaIdsAsync(cancellationToken);
                    foreach (var orderId in active)
                        Start(orderId, cancellationToken);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    _log.LoopFailed(exception);
                }

                using var tick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                await Task.WhenAny(wake.Task, Task.Delay(_tick, tick.Token));
                tick.Cancel();
            }
        }
        finally
        {
            await Task.WhenAll(_running.Values);
        }
    }

    /// <summary>Pokreće zadatak za sagu koja ga nema.</summary>
    private void Start(string orderId, CancellationToken cancellationToken)
    {
        if (_running.ContainsKey(orderId))
            return;

        // Zadatak počinje tek kada je upisan u _running, pa ga njegov kraj sigurno uklanja.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _running[orderId] = RunSagaAsync(orderId, started.Task, cancellationToken);
        started.SetResult();
    }

    private async Task RunSagaAsync(string orderId, Task started, CancellationToken cancellationToken)
    {
        await started;
        var retry = false;
        try
        {
            TimeSpan? delay;
            await _parallel.WaitAsync(cancellationToken);
            try
            {
                delay = await DriveAsync(orderId, cancellationToken);
            }
            finally
            {
                _parallel.Release();
            }

            // Razmak se čeka bez mjesta među 16, a saga za to vrijeme i dalje ima samo ovaj zadatak.
            if (delay is { } wait)
            {
                await Task.Delay(wait, cancellationToken);
                retry = true;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _running.TryRemove(orderId, out _);
        }

        if (retry)
            Wake();
    }

    /// <summary>
    /// Pomjera sagu dok ne mora da čeka. Vraća razmak prije ponavljanja ako korak nije uspio, a inače null.
    /// </summary>
    private async Task<TimeSpan?> DriveAsync(string orderId, CancellationToken cancellationToken)
    {
        Saga? saga = null;
        SagaCall? call = null;
        try
        {
            while (true)
            {
                call = null;
                var read = await _store.ReadAsync(orderId, cancellationToken);
                if (read is null)
                    return Refuse(orderId, null, "Saga je u activeSagas, a nema je u sagas.");

                saga = read.Saga;
                var decision = SagaDecider.Next(saga, read.Signals, _clock);

                // Pozivi istog koraka idu jedan za drugim, a saga se ne mijenja dok ih Apply vraća (tech.md 5.5).
                while (decision is SagaDecision.Call next)
                {
                    call = next.Request;
                    var result = await InvokeAsync(call, cancellationToken);
                    decision = SagaDecider.Apply(saga, call, result, _clock);
                }

                call = null;
                switch (decision)
                {
                    case SagaDecision.Wait wait:
                        if (wait.Until is { } until)
                            WakeAt(until, cancellationToken);
                        return null;

                    case SagaDecision.Save save:
                        if (!IsAllowed(saga, save.Saga))
                            return Refuse(orderId, saga, Transition(saga, save.Saga));

                        await _store.SaveAsync(save.Saga, cancellationToken);
                        Saved(orderId, save.Saga);
                        break;

                    case SagaDecision.BeginTakeoff begin:
                        if (!IsAllowed(saga, begin.Saga))
                            return Refuse(orderId, saga, Transition(saga, begin.Saga));

                        // Signali se ponovo provjeravaju u transakciji koja upisuje TakingOff (tech.md 6.2).
                        var waiting = saga;
                        var begun = await _store.TryBeginTakeoffAsync(
                            begin.Saga,
                            signals => SagaDecider.Next(waiting, signals, _clock) is SagaDecision.BeginTakeoff,
                            cancellationToken);

                        if (!begun)
                            return null;

                        Saved(orderId, begin.Saga);
                        break;

                    case SagaDecision.Finish finish:
                        if (!IsAllowed(saga, finish.Saga))
                            return Refuse(orderId, saga, Transition(saga, finish.Saga));

                        await _store.FinishAsync(finish.Saga, cancellationToken);
                        Saved(orderId, finish.Saga);
                        _failures.TryRemove(orderId, out _);
                        return null;

                    case SagaDecision.Unexpected unexpected:
                        return Refuse(orderId, saga, unexpected.Problem);

                    default:
                        throw new InvalidOperationException($"Nepoznata odluka sage: {decision}.");
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var failures = Failed(orderId);
            _log.StepFailed(orderId, saga, call, failures, failures >= ErrorAfterFailures, exception);
            return RetryDelay(failures, Random.Shared);
        }
    }

    private Task<SagaCallResult> InvokeAsync(SagaCall call, CancellationToken cancellationToken) => call switch
    {
        CreateAndHoldCall create => _participants.CreateAndHoldAsync(create, cancellationToken),
        SetStatusCall status => _participants.SetStatusAsync(status, cancellationToken),
        AssignCall assign => _participants.AssignAsync(assign, cancellationToken),
        ReserveCall reserve => ReserveAsync(reserve, cancellationToken),
        ReleaseSlotCall release => _participants.ReleaseSlotAsync(release, cancellationToken),
        ChargeCall charge => _participants.ChargeAsync(charge, cancellationToken),
        ConfirmEntryCall confirm => _participants.ConfirmEntryAsync(confirm, cancellationToken),
        TakeOffCall takeOff => _participants.TakeOffAsync(takeOff, cancellationToken),
        ReleaseDroneCall release => _participants.ReleaseDroneAsync(release, cancellationToken),
        RefundChargeCall refund => _participants.RefundChargeAsync(refund, cancellationToken),
        FinishUnflownCall finish => _participants.FinishUnflownAsync(finish, cancellationToken),
        AbortCall abort => _participants.AbortAsync(abort, cancellationToken),
        StormRefundCall refund => _participants.StormRefundAsync(refund, cancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(call), call, "Nepoznat poziv učesnika."),
    };

    /// <summary>Pauza iz testnog režima prije para, pa Reserve (tech.md 5.2 i 9).</summary>
    private async Task<SagaCallResult> ReserveAsync(ReserveCall call, CancellationToken cancellationToken)
    {
        if (call.DelayBeforeMs is int delayMs and > 0)
            await Task.Delay(delayMs, cancellationToken);

        return await _participants.ReserveAsync(call, cancellationToken);
    }

    /// <summary>Budi petlju u trenutku <paramref name="until"/>, ako je bliži od sljedećeg otkucaja.</summary>
    private void WakeAt(DateTime until, CancellationToken cancellationToken)
    {
        var delay = until - _clock.UtcNow;
        if (delay >= _tick)
            return;

        _ = WakeAfterAsync(delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(1), cancellationToken);
    }

    private async Task WakeAfterAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken);
            Wake();
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Nemoguć ishod ili nedozvoljen prelaz: saga se ne mijenja, greška ide u log, a korak se ponavlja.</summary>
    private TimeSpan Refuse(string orderId, Saga? saga, string problem)
    {
        _log.Unexpected(orderId, saga, problem);
        return RetryDelay(Failed(orderId), Random.Shared);
    }

    private void Saved(string orderId, Saga saga)
    {
        _failures.TryRemove(orderId, out _);
        _log.StateSaved(saga);
    }

    private int Failed(string orderId) => _failures.AddOrUpdate(orderId, 1, (_, failures) => failures + 1);

    private static bool IsAllowed(Saga from, Saga to) =>
        from.State == to.State || SagaTransitions.IsAllowed(from.State, to.State);

    private static string Transition(Saga from, Saga to) => $"Prelaz sage {from.State} → {to.State} nije dozvoljen.";

    private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
