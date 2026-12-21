namespace Domain;

/// <summary>
/// Šta SagaRunner radi sljedeće sa sagom (tech.md 5.5). Vraćaju je <see cref="SagaDecider.Next"/> i
/// <see cref="SagaDecider.Apply"/>. Saga u odluci je novo stanje, napravljeno sa <c>with</c>.
/// </summary>
public abstract record SagaDecision
{
    private SagaDecision()
    {
    }

    /// <summary>
    /// Nema posla do trenutka <paramref name="Until"/> (UTC), ili do novog signala. Bez roka
    /// (<c>null</c>) saga čeka samo signal.
    /// </summary>
    public sealed record Wait(DateTime? Until) : SagaDecision;

    /// <summary>Upiši novo stanje sage, bez poziva učesniku.</summary>
    public sealed record Save(Saga Saga) : SagaDecision;

    /// <summary>
    /// Pozovi učesnika. Stanje sage je već upisano i ne mijenja se prije poziva. Kada Apply vrati ovu
    /// odluku, to je sljedeći poziv istog koraka, a saga ostaje kakva je bila (tech.md 5.5).
    /// </summary>
    public sealed record Call(SagaCall Request) : SagaDecision;

    /// <summary>
    /// Počni polijetanje: u jednoj transakciji provjeri signale i upiši <paramref name="Saga"/> u
    /// stanju TakingOff (tech.md 6.2).
    /// </summary>
    public sealed record BeginTakeoff(Saga Saga) : SagaDecision;

    /// <summary>Završi sagu: upiši je u stanju Done i ukloni iz <c>activeSagas</c> i <c>signals</c>, u jednoj transakciji.</summary>
    public sealed record Finish(Saga Saga) : SagaDecision;

    /// <summary>
    /// Ishod koji u ispravnom toku nije moguć, npr. Charge vrati NotProcessing (tech.md 5.5). Saga se ne
    /// mijenja, a <paramref name="Problem"/> se upisuje u log kao greška.
    /// </summary>
    public sealed record Unexpected(string Problem) : SagaDecision;
}
