namespace Domain;

/// <summary>
/// Pozivi učesnika sage (tech.md 5.5). Implementacija u orkestratoru pravi proksi preko
/// <c>Infrastructure.Proxies</c> i prevodi poziv u zahtjev iz <c>Contracts</c>, a rezultat u
/// <see cref="SagaCallResult"/>. Poslovni ishod je vrijednost enuma u rezultatu; izuzetak znači
/// nepoznat ishod, pa SagaRunner ponavlja isti korak sa istim argumentima.
/// </summary>
public interface ISagaParticipants
{
    /// <summary><c>IOrderService.CreateAndHoldAsync</c>; ishod je <see cref="CreateAndHoldOutcome"/>.</summary>
    Task<SagaCallResult> CreateAndHoldAsync(CreateAndHoldCall call, CancellationToken cancellationToken);

    /// <summary><c>IOrderService.SetStatusAsync</c>; ishod je <see cref="SetStatusOutcome"/>.</summary>
    Task<SagaCallResult> SetStatusAsync(SetStatusCall call, CancellationToken cancellationToken);

    /// <summary><c>IDroneService.AssignAsync</c>; ishod je <see cref="AssignOutcome"/>, uz Assigned i droneId.</summary>
    Task<SagaCallResult> AssignAsync(AssignCall call, CancellationToken cancellationToken);

    /// <summary><c>IAirspaceService.ReserveAsync</c>; ishod je <see cref="ReserveOutcome"/>, uz Closed i closureId.</summary>
    Task<SagaCallResult> ReserveAsync(ReserveCall call, CancellationToken cancellationToken);

    /// <summary><c>IAirspaceService.ReleaseAsync</c>; ishod je <see cref="SlotReleaseOutcome"/>.</summary>
    Task<SagaCallResult> ReleaseSlotAsync(ReleaseSlotCall call, CancellationToken cancellationToken);

    /// <summary><c>IOrderService.ChargeAsync</c>; ishod je <see cref="ChargeOutcome"/>.</summary>
    Task<SagaCallResult> ChargeAsync(ChargeCall call, CancellationToken cancellationToken);

    /// <summary><c>IAirspaceService.ConfirmEntryAsync</c>; ishod je <see cref="ConfirmEntryOutcome"/>, uz Closed i closureId.</summary>
    Task<SagaCallResult> ConfirmEntryAsync(ConfirmEntryCall call, CancellationToken cancellationToken);

    /// <summary><c>IDroneService.TakeOffAsync</c>; ishod je <see cref="TakeOffOutcome"/>.</summary>
    Task<SagaCallResult> TakeOffAsync(TakeOffCall call, CancellationToken cancellationToken);

    /// <summary><c>IDroneService.ReleaseAsync</c>; ishod je <see cref="DroneReleaseOutcome"/>.</summary>
    Task<SagaCallResult> ReleaseDroneAsync(ReleaseDroneCall call, CancellationToken cancellationToken);

    /// <summary><c>IOrderService.RefundChargeAsync</c>; ishod je <see cref="RefundChargeOutcome"/>.</summary>
    Task<SagaCallResult> RefundChargeAsync(RefundChargeCall call, CancellationToken cancellationToken);

    /// <summary><c>IOrderService.FinishUnflownAsync</c>; ishod je <see cref="FinishUnflownOutcome"/>.</summary>
    Task<SagaCallResult> FinishUnflownAsync(FinishUnflownCall call, CancellationToken cancellationToken);

    /// <summary><c>IDroneService.AbortAsync</c>; ishod je <see cref="AbortOutcome"/>, uz Aborted i k.</summary>
    Task<SagaCallResult> AbortAsync(AbortCall call, CancellationToken cancellationToken);

    /// <summary><c>IOrderService.StormRefundAsync</c>; ishod je <see cref="StormRefundOutcome"/>.</summary>
    Task<SagaCallResult> StormRefundAsync(StormRefundCall call, CancellationToken cancellationToken);
}
