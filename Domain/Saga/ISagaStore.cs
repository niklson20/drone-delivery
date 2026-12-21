namespace Domain;

/// <summary>
/// Stanje saga za <see cref="SagaRunner"/> (tech.md 5.5): <c>sagas</c>, <c>signals</c> i <c>activeSagas</c>
/// iz db.md 7. Implementacija je u orkestratoru, nad Reliable Collections; u testovima je u memoriji.
/// Svaki izuzetak znači nepoznat ishod: SagaRunner ponavlja isti korak.
/// </summary>
public interface ISagaStore
{
    /// <summary>orderId svih saga iz <c>activeSagas</c>.</summary>
    Task<IReadOnlyList<string>> GetActiveSagaIdsAsync(CancellationToken cancellationToken);

    /// <summary>Saga i njeni signali, ili null ako sage nema.</summary>
    Task<SagaWithSignals?> ReadAsync(string orderId, CancellationToken cancellationToken);

    /// <summary>Upisuje novo stanje sage, prije poziva koji ono traži.</summary>
    Task SaveAsync(Saga saga, CancellationToken cancellationToken);

    /// <summary>
    /// Atomičan početak polijetanja (tech.md 6.2): u jednoj transakciji zaključava red sage, čita njene
    /// signale i, ako <paramref name="mayTakeOff"/> za njih vrati true, upisuje <paramref name="takingOff"/>.
    /// Vraća da li je saga upisana.
    /// </summary>
    Task<bool> TryBeginTakeoffAsync(
        Saga takingOff, Func<IReadOnlyCollection<Signal>, bool> mayTakeOff, CancellationToken cancellationToken);

    /// <summary>
    /// Upisuje sagu u stanju Done i uklanja je iz <c>activeSagas</c> i <c>signals</c>, u jednoj transakciji.
    /// </summary>
    Task FinishAsync(Saga done, CancellationToken cancellationToken);
}

/// <summary>
/// Saga i njeni signali, pročitani zajedno. Postoji samo u memoriji petlje, kao <see cref="SagaDecision"/>,
/// pa nema <c>[DataContract]</c>.
/// </summary>
public sealed record SagaWithSignals(Saga Saga, Signal[] Signals);
