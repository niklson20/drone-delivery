namespace Domain;

/// <summary>
/// Dozvoljeni prelazi stanja sage (tabela „Prelazi" u db.md 7). Petlja sage odbija svaki drugi.
/// Jedini prelaz u isto stanje je Reserving → Reserving, za novi pokušaj rezervacije.
/// </summary>
public static class SagaTransitions
{
    private static readonly Dictionary<SagaState, SagaState[]> Allowed = new()
    {
        [SagaState.Creating] = [SagaState.Assigning, SagaState.Done, SagaState.Compensating],
        [SagaState.Assigning] = [SagaState.Reserving, SagaState.Compensating],
        [SagaState.Reserving] = [SagaState.Reserving, SagaState.Charging, SagaState.Compensating],
        [SagaState.Charging] = [SagaState.WaitingTakeoff, SagaState.Compensating],
        [SagaState.WaitingTakeoff] = [SagaState.TakingOff, SagaState.Compensating],
        [SagaState.TakingOff] = [SagaState.InFlight, SagaState.Compensating],
        [SagaState.InFlight] = [SagaState.Done, SagaState.StormReturning],
        [SagaState.StormReturning] = [SagaState.Done],
        [SagaState.Compensating] = [SagaState.Done],
    };

    /// <summary>Da li je dozvoljen prelaz iz <paramref name="from"/> u <paramref name="to"/>.</summary>
    public static bool IsAllowed(SagaState from, SagaState to) =>
        Allowed.TryGetValue(from, out var targets) && targets.Contains(to);
}
