using Domain;

namespace Tests;

/// <summary>
/// <see cref="ISagaStore"/> u memoriji, za testove petlje bez klastera (tech.md 5.5): <c>sagas</c>,
/// <c>signals</c> i <c>activeSagas</c> iz db.md 7. Svaka operacija je atomična, kao transakcija.
/// </summary>
public sealed class InMemorySagaStore : ISagaStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Saga> _sagas = [];
    private readonly HashSet<string> _active = [];
    private readonly Dictionary<string, (string OrderId, Signal Signal)> _signals = [];

    /// <summary>Poziva se sa orderId na početku svake operacije petlje; može da kasni ili baci izuzetak.</summary>
    public Func<string, CancellationToken, Task>? BeforeOperation { get; set; }

    /// <summary>Poziva se poslije svakog upisa sage iz petlje, dok je zaključano.</summary>
    public event Action<Saga>? Saved;

    /// <summary>Nova saga u <c>sagas</c> i <c>activeSagas</c>, kao Start u orkestratoru.</summary>
    public void Add(Saga saga)
    {
        lock (_lock)
        {
            _sagas.Add(saga.OrderId, saga);
            _active.Add(saga.OrderId);
        }
    }

    /// <summary>Upisuje signal pod ključem iz db.md 3; za završenu sagu se ne upisuje (db.md 7).</summary>
    public void AddSignal(string key, string orderId, Signal signal)
    {
        lock (_lock)
        {
            if (_sagas.TryGetValue(orderId, out var saga) && saga.State != SagaState.Done)
                _signals.TryAdd(key, (orderId, signal));
        }
    }

    public Saga Get(string orderId)
    {
        lock (_lock)
            return _sagas[orderId];
    }

    public bool IsActive(string orderId)
    {
        lock (_lock)
            return _active.Contains(orderId);
    }

    public int SignalCount(string orderId)
    {
        lock (_lock)
            return _signals.Values.Count(signal => signal.OrderId == orderId);
    }

    public async Task<IReadOnlyList<string>> GetActiveSagaIdsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield();
        lock (_lock)
            return _active.ToArray();
    }

    public async Task<SagaWithSignals?> ReadAsync(string orderId, CancellationToken cancellationToken)
    {
        await BeforeAsync(orderId, cancellationToken);
        lock (_lock)
        {
            return _sagas.TryGetValue(orderId, out var saga)
                ? new SagaWithSignals(saga, SignalsOf(orderId))
                : null;
        }
    }

    public async Task SaveAsync(Saga saga, CancellationToken cancellationToken)
    {
        await BeforeAsync(saga.OrderId, cancellationToken);
        lock (_lock)
        {
            if (!_active.Contains(saga.OrderId))
                throw new InvalidOperationException($"Saga {saga.OrderId} nije aktivna.");

            _sagas[saga.OrderId] = saga;
            Saved?.Invoke(saga);
        }
    }

    public async Task<bool> TryBeginTakeoffAsync(
        Saga takingOff, Func<IReadOnlyCollection<Signal>, bool> mayTakeOff, CancellationToken cancellationToken)
    {
        await BeforeAsync(takingOff.OrderId, cancellationToken);
        lock (_lock)
        {
            if (!mayTakeOff(SignalsOf(takingOff.OrderId)))
                return false;

            _sagas[takingOff.OrderId] = takingOff;
            Saved?.Invoke(takingOff);
            return true;
        }
    }

    public async Task FinishAsync(Saga done, CancellationToken cancellationToken)
    {
        await BeforeAsync(done.OrderId, cancellationToken);
        lock (_lock)
        {
            if (done.State != SagaState.Done)
                throw new InvalidOperationException($"Završetak sage {done.OrderId} u stanju {done.State}.");

            _sagas[done.OrderId] = done;
            _active.Remove(done.OrderId);
            foreach (var key in _signals.Where(signal => signal.Value.OrderId == done.OrderId).Select(signal => signal.Key).ToArray())
                _signals.Remove(key);

            Saved?.Invoke(done);
        }
    }

    private Signal[] SignalsOf(string orderId) =>
        _signals.Values.Where(signal => signal.OrderId == orderId).Select(signal => signal.Signal).ToArray();

    private async Task BeforeAsync(string orderId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (BeforeOperation is { } before)
            await before(orderId, cancellationToken);
        else
            await Task.Yield();
    }
}
