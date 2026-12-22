using Domain;

namespace Tests;

/// <summary>
/// Lažni učesnici sage za testove petlje: bilježe svaki poziv i odgovaraju uspjehom, osim kada
/// <see cref="Before"/> zakasni, baci izuzetak ili <see cref="Answer"/> zada drugi ishod.
/// </summary>
public sealed class FakeSagaParticipants : ISagaParticipants
{
    public const string DroneId = "z0-d1";
    public const string ClosureId = "c1c1c1c1-0000-0000-0000-000000000001";

    private readonly List<SagaCall> _calls = [];

    /// <summary>Poziva se poslije bilježenja, prije odgovora; izuzetak iz njega je nepoznat ishod poziva.</summary>
    public Func<SagaCall, CancellationToken, Task>? Before { get; set; }

    /// <summary>Ishod umjesto podrazumijevanog uspjeha, ili null za uspjeh.</summary>
    public Func<SagaCall, SagaCallResult?>? Answer { get; set; }

    public SagaCall[] Calls
    {
        get
        {
            lock (_calls)
                return _calls.ToArray();
        }
    }

    public SagaCall[] CallsOf(string orderId) => Calls.Where(call => OrderIdOf(call) == orderId).ToArray();

    public void ClearCalls()
    {
        lock (_calls)
            _calls.Clear();
    }

    public static string OrderIdOf(SagaCall call) => call switch
    {
        CreateAndHoldCall c => c.OrderId,
        SetStatusCall c => c.OrderId,
        AssignCall c => c.OrderId,
        ReserveCall c => c.OrderId,
        ReleaseSlotCall c => c.OrderId,
        ChargeCall c => c.OrderId,
        ConfirmEntryCall c => c.OrderId,
        TakeOffCall c => c.OrderId,
        ReleaseDroneCall c => c.OrderId,
        RefundChargeCall c => c.OrderId,
        FinishUnflownCall c => c.OrderId,
        AbortCall c => c.OrderId,
        StormRefundCall c => c.OrderId,
        _ => throw new ArgumentOutOfRangeException(nameof(call), call, "Nepoznat poziv."),
    };

    public Task<SagaCallResult> CreateAndHoldAsync(CreateAndHoldCall call, CancellationToken cancellationToken) =>
        AnswerAsync(call, new SagaCallResult(CreateAndHoldOutcome.Held), cancellationToken);

    public Task<SagaCallResult> SetStatusAsync(SetStatusCall call, CancellationToken cancellationToken) =>
        AnswerAsync(call, new SagaCallResult(SetStatusOutcome.Ok), cancellationToken);

    public Task<SagaCallResult> AssignAsync(AssignCall call, CancellationToken cancellationToken) =>
        AnswerAsync(call, new SagaCallResult(AssignOutcome.Assigned) { DroneId = DroneId }, cancellationToken);

    public Task<SagaCallResult> ReserveAsync(ReserveCall call, CancellationToken cancellationToken) =>
        AnswerAsync(call, new SagaCallResult(ReserveOutcome.Reserved), cancellationToken);

    public Task<SagaCallResult> ReleaseSlotAsync(ReleaseSlotCall call, CancellationToken cancellationToken) =>
        AnswerAsync(call, new SagaCallResult(SlotReleaseOutcome.Ok), cancellationToken);

    public Task<SagaCallResult> ChargeAsync(ChargeCall call, CancellationToken cancellationToken) =>
        AnswerAsync(call, new SagaCallResult(ChargeOutcome.Charged), cancellationToken);

    public Task<SagaCallResult> ConfirmEntryAsync(ConfirmEntryCall call, CancellationToken cancellationToken) =>
        AnswerAsync(call, new SagaCallResult(ConfirmEntryOutcome.Open), cancellationToken);

    public Task<SagaCallResult> TakeOffAsync(TakeOffCall call, CancellationToken cancellationToken) =>
        AnswerAsync(call, new SagaCallResult(TakeOffOutcome.Ok), cancellationToken);

    public Task<SagaCallResult> ReleaseDroneAsync(ReleaseDroneCall call, CancellationToken cancellationToken) =>
        AnswerAsync(call, new SagaCallResult(DroneReleaseOutcome.Ok), cancellationToken);

    public Task<SagaCallResult> RefundChargeAsync(RefundChargeCall call, CancellationToken cancellationToken) =>
        AnswerAsync(call, new SagaCallResult(RefundChargeOutcome.Ok), cancellationToken);

    public Task<SagaCallResult> FinishUnflownAsync(FinishUnflownCall call, CancellationToken cancellationToken) =>
        AnswerAsync(call, new SagaCallResult(FinishUnflownOutcome.Ok), cancellationToken);

    public Task<SagaCallResult> AbortAsync(AbortCall call, CancellationToken cancellationToken) =>
        AnswerAsync(call, new SagaCallResult(AbortOutcome.Aborted) { AbortK = 1 }, cancellationToken);

    public Task<SagaCallResult> StormRefundAsync(StormRefundCall call, CancellationToken cancellationToken) =>
        AnswerAsync(call, new SagaCallResult(StormRefundOutcome.Ok), cancellationToken);

    private async Task<SagaCallResult> AnswerAsync(SagaCall call, SagaCallResult success, CancellationToken cancellationToken)
    {
        lock (_calls)
            _calls.Add(call);

        if (Before is { } before)
            await before(call, cancellationToken);
        else
            await Task.Yield();

        return Answer?.Invoke(call) ?? success;
    }
}
