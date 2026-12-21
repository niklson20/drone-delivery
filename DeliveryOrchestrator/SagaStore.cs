using Contracts;
using Domain;
using Microsoft.ServiceFabric.Data;
using Microsoft.ServiceFabric.Data.Collections;

namespace DeliveryOrchestrator;

/// <summary>
/// Kolekcije orkestratora (db.md 7): <c>sagas</c>, <c>signals</c> i <c>activeSagas</c>, i
/// <see cref="ISagaStore"/> nad njima za <see cref="SagaRunner"/> (tech.md 5.5).
/// <para>
/// Svaka transakcija koja mijenja sagu ili njene signale prvo zaključava red sage sa
/// <c>LockMode.Update</c>, zatim red u <c>activeSagas</c>, pa redove u <c>signals</c>. Zaključan red
/// sage čini da upis signala i upis TakingOff ili Done idu jedan za drugim (db.md 7, tech.md 6.2).
/// </para>
/// </summary>
internal sealed class SagaStore : ISagaStore
{
    private const string SagasDictionary = "sagas";
    private const string SignalsDictionary = "signals";
    private const string ActiveSagasDictionary = "activeSagas";

    // Čekanje na zaključan red traje najviše 2 s (tech.md 4).
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    private readonly IReliableStateManager _stateManager;

    public SagaStore(IReliableStateManager stateManager)
    {
        _stateManager = stateManager;
    }

    public Task<IReliableDictionary<string, Saga>> SagasAsync() =>
        _stateManager.GetOrAddAsync<IReliableDictionary<string, Saga>>(SagasDictionary);

    public Task<IReliableDictionary<string, Signal>> SignalsAsync() =>
        _stateManager.GetOrAddAsync<IReliableDictionary<string, Signal>>(SignalsDictionary);

    public Task<IReliableDictionary<string, bool>> ActiveSagasAsync() =>
        _stateManager.GetOrAddAsync<IReliableDictionary<string, bool>>(ActiveSagasDictionary);

    public ITransaction CreateTransaction() => _stateManager.CreateTransaction();

    /// <summary>Zaključava red sage sa <c>LockMode.Update</c>; prvi korak svake transakcije koja mijenja sagu.</summary>
    public static async Task<Saga?> LockSagaAsync(IReliableDictionary<string, Saga> sagas, ITransaction tx,
        string orderId, CancellationToken cancellationToken)
    {
        var saga = await sagas.TryGetValueAsync(tx, orderId, LockMode.Update, LockTimeout, cancellationToken);
        return saga.HasValue ? saga.Value : null;
    }

    /// <summary>
    /// Upisuje novu sagu u <c>sagas</c> i <c>activeSagas</c>, u transakciji u kojoj je red sage već
    /// zaključan i prazan (db.md 7).
    /// </summary>
    public async Task AddAsync(ITransaction tx, Saga saga, CancellationToken cancellationToken)
    {
        var sagas = await SagasAsync();
        var active = await ActiveSagasAsync();
        await sagas.AddAsync(tx, saga.OrderId, saga, LockTimeout, cancellationToken);
        await active.AddAsync(tx, saga.OrderId, true, LockTimeout, cancellationToken);
    }

    /// <summary>
    /// Upisuje signal ako ga još nema, u transakciji u kojoj je red sage već zaključan. Ključ je isti
    /// pri svakom ponavljanju, pa dupla poruka nema dodatni efekat (db.md 7). Vraća da li je upisan.
    /// </summary>
    public async Task<bool> TryAddSignalAsync(ITransaction tx, string key, Signal signal, CancellationToken cancellationToken)
    {
        var signals = await SignalsAsync();
        return await signals.TryAddAsync(tx, key, signal, LockTimeout, cancellationToken);
    }

    /// <summary>Da li postoji signal sa ključem; samo čitanje.</summary>
    public async Task<bool> HasSignalAsync(ITransaction tx, string key, CancellationToken cancellationToken)
    {
        var signals = await SignalsAsync();
        return (await signals.TryGetValueAsync(tx, key, LockTimeout, cancellationToken)).HasValue;
    }

    /// <summary>Sage, aktivne sage i signali ove particije, za snimak (db.md 11).</summary>
    public async Task<OrchestratorSnapshot> SnapshotAsync(CancellationToken cancellationToken)
    {
        var sagas = await SagasAsync();
        var signals = await SignalsAsync();
        var active = await ActiveSagasAsync();

        using var tx = CreateTransaction();
        var activeIds = await ReadAllAsync(active, tx, (key, _) => key, cancellationToken);
        return new OrchestratorSnapshot
        {
            Sagas = await ReadAllAsync(sagas, tx, (_, saga) => saga, cancellationToken),
            ActiveSagaCount = activeIds.Length,
            ActiveSagaIds = activeIds,
            Signals = await ReadAllAsync(signals, tx, (key, signal) => new SignalEntry { Key = key, Signal = signal },
                cancellationToken),
        };
    }

    public async Task<IReadOnlyList<string>> GetActiveSagaIdsAsync(CancellationToken cancellationToken)
    {
        var active = await ActiveSagasAsync();

        using var tx = CreateTransaction();
        return await ReadAllAsync(active, tx, (key, _) => key, cancellationToken);
    }

    public async Task<SagaWithSignals?> ReadAsync(string orderId, CancellationToken cancellationToken)
    {
        var sagas = await SagasAsync();

        using var tx = CreateTransaction();
        var saga = await sagas.TryGetValueAsync(tx, orderId, LockTimeout, cancellationToken);
        if (!saga.HasValue)
            return null;

        var signals = await SignalsOfAsync(tx, orderId, cancellationToken);
        return new SagaWithSignals(saga.Value, signals.Select(s => s.Signal).ToArray());
    }

    public async Task SaveAsync(Saga saga, CancellationToken cancellationToken)
    {
        var sagas = await SagasAsync();

        using var tx = CreateTransaction();
        if (await LockSagaAsync(sagas, tx, saga.OrderId, cancellationToken) is null)
            throw new InvalidOperationException($"Saga {saga.OrderId} ne postoji, pa se ne može upisati.");

        await sagas.SetAsync(tx, saga.OrderId, saga, LockTimeout, cancellationToken);
        await tx.CommitAsync();
    }

    public async Task<bool> TryBeginTakeoffAsync(
        Saga takingOff, Func<IReadOnlyCollection<Signal>, bool> mayTakeOff, CancellationToken cancellationToken)
    {
        var sagas = await SagasAsync();

        using var tx = CreateTransaction();

        // Red sage je zaključan dok se čitaju signali i upisuje TakingOff, pa otkazivanje, koje zaključava
        // isti red prije upisa signala, ne može proći između provjere i upisa (db.md 7, tech.md 6.2).
        var current = await LockSagaAsync(sagas, tx, takingOff.OrderId, cancellationToken);
        if (current is not { State: SagaState.WaitingTakeoff })
            return false;

        var signals = await SignalsOfAsync(tx, takingOff.OrderId, cancellationToken);
        if (!mayTakeOff(signals.Select(s => s.Signal).ToArray()))
            return false;

        await sagas.SetAsync(tx, takingOff.OrderId, takingOff, LockTimeout, cancellationToken);
        await tx.CommitAsync();
        return true;
    }

    public async Task FinishAsync(Saga done, CancellationToken cancellationToken)
    {
        if (done.State != SagaState.Done)
            throw new InvalidOperationException($"Završetak sage {done.OrderId} u stanju {done.State}.");

        var sagas = await SagasAsync();
        var active = await ActiveSagasAsync();
        var signals = await SignalsAsync();

        using var tx = CreateTransaction();
        if (await LockSagaAsync(sagas, tx, done.OrderId, cancellationToken) is null)
            throw new InvalidOperationException($"Saga {done.OrderId} ne postoji, pa se ne može završiti.");

        // Done, uklanjanje iz activeSagas i brisanje signala su u istoj transakciji (db.md 7, T16).
        await sagas.SetAsync(tx, done.OrderId, done, LockTimeout, cancellationToken);
        await active.TryRemoveAsync(tx, done.OrderId, LockTimeout, cancellationToken);
        foreach (var (key, _) in await SignalsOfAsync(tx, done.OrderId, cancellationToken))
            await signals.TryRemoveAsync(tx, key, LockTimeout, cancellationToken);

        await tx.CommitAsync();
    }

    /// <summary>Signali jedne sage, sa ključevima, po ključu iz <c>Keys</c>.</summary>
    private async Task<(string Key, Signal Signal)[]> SignalsOfAsync(ITransaction tx, string orderId,
        CancellationToken cancellationToken)
    {
        var signals = await SignalsAsync();
        var all = await ReadAllAsync(signals, tx, (key, signal) => (Key: key, Signal: signal), cancellationToken);
        return all.Where(s => Keys.IsSignalKeyOf(s.Key, orderId)).ToArray();
    }

    /// <summary>Svi redovi kolekcije, pretvoreni u zapise.</summary>
    private static async Task<T[]> ReadAllAsync<TValue, T>(IReliableDictionary<string, TValue> dictionary,
        ITransaction tx, Func<string, TValue, T> select, CancellationToken cancellationToken)
    {
        var rows = new List<T>();
        var enumerable = await dictionary.CreateEnumerableAsync(tx);
        using var enumerator = enumerable.GetAsyncEnumerator();
        while (await enumerator.MoveNextAsync(cancellationToken))
            rows.Add(select(enumerator.Current.Key, enumerator.Current.Value));

        return rows.ToArray();
    }
}
