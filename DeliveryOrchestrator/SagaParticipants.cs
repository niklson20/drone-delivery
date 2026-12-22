using Contracts;
using Domain;
using Infrastructure;

namespace DeliveryOrchestrator;

/// <summary>
/// Pozivi učesnika sage (tech.md 5.5) preko <see cref="Proxies"/>, na particiji iz poglavlja 4:
/// OrderService po userId, DroneService po zoni, AirspaceService po sektoru. Zahtjev iz poziva i
/// rezultat iz <c>Contracts</c> prevode se bez izmjene vrijednosti, pa ponovljen poziv šalje iste
/// argumente. Izuzetak se ne hvata: za SagaRunner on znači nepoznat ishod.
/// </summary>
internal sealed class SagaParticipants : ISagaParticipants
{
    private readonly Proxies _proxies;

    public SagaParticipants(Proxies proxies)
    {
        _proxies = proxies;
    }

    public async Task<SagaCallResult> CreateAndHoldAsync(CreateAndHoldCall call, CancellationToken cancellationToken)
    {
        var result = await Orders(call.UserId).CreateAndHoldAsync(new CreateOrderRequest
        {
            OrderId = call.OrderId,
            UserId = call.UserId,
            DestX = call.DestX,
            DestY = call.DestY,
            PriceCents = call.PriceCents,
            ForceReject = call.ForceReject,
        }, cancellationToken);
        return new SagaCallResult(result.Outcome);
    }

    public async Task<SagaCallResult> SetStatusAsync(SetStatusCall call, CancellationToken cancellationToken)
    {
        var result = await Orders(call.UserId).SetStatusAsync(call.UserId, call.OrderId, call.Status, cancellationToken);
        return new SagaCallResult(result.Outcome);
    }

    public async Task<SagaCallResult> AssignAsync(AssignCall call, CancellationToken cancellationToken)
    {
        var result = await Drones(call.ZoneId).AssignAsync(call.OrderId, cancellationToken);
        return new SagaCallResult(result.Outcome) { DroneId = result.DroneId };
    }

    public async Task<SagaCallResult> ReserveAsync(ReserveCall call, CancellationToken cancellationToken)
    {
        // Pauzu iz testnog režima (DelayBeforeMs) čeka SagaRunner prije ovog poziva.
        var result = await Airspace(call.SectorId).ReserveAsync(new ReserveRequest
        {
            OrderId = call.OrderId,
            DroneId = call.DroneId,
            Attempt = call.Attempt,
            SectorId = call.SectorId,
            Slot = call.Slot,
        }, cancellationToken);
        return new SagaCallResult(result.Outcome) { ClosureId = result.ClosureId };
    }

    public async Task<SagaCallResult> ReleaseSlotAsync(ReleaseSlotCall call, CancellationToken cancellationToken)
    {
        var result = await Airspace(call.SectorId)
            .ReleaseAsync(call.OrderId, call.Attempt, call.SectorId, call.Slot, cancellationToken);
        return new SagaCallResult(result.Outcome);
    }

    public async Task<SagaCallResult> ChargeAsync(ChargeCall call, CancellationToken cancellationToken)
    {
        var result = await Orders(call.UserId).ChargeAsync(call.UserId, call.OrderId, call.DepartureSlot, cancellationToken);
        return new SagaCallResult(result.Outcome);
    }

    public async Task<SagaCallResult> ConfirmEntryAsync(ConfirmEntryCall call, CancellationToken cancellationToken)
    {
        var result = await Airspace(call.SectorId).ConfirmEntryAsync(call.OrderId, call.SectorId, call.Slot, cancellationToken);
        return new SagaCallResult(result.Outcome) { ClosureId = result.ClosureId };
    }

    public async Task<SagaCallResult> TakeOffAsync(TakeOffCall call, CancellationToken cancellationToken)
    {
        var result = await Drones(call.ZoneId).TakeOffAsync(new TakeOffRequest
        {
            OrderId = call.OrderId,
            Route = call.Route,
            DepartureSlot = call.DepartureSlot,
        }, cancellationToken);
        return new SagaCallResult(result.Outcome);
    }

    public async Task<SagaCallResult> ReleaseDroneAsync(ReleaseDroneCall call, CancellationToken cancellationToken)
    {
        // StormClosureId ostaje u sagi; DroneService ga ne prima (tech.md 6.2).
        var result = await Drones(call.ZoneId).ReleaseAsync(call.OrderId, cancellationToken);
        return new SagaCallResult(result.Outcome);
    }

    public async Task<SagaCallResult> RefundChargeAsync(RefundChargeCall call, CancellationToken cancellationToken)
    {
        var result = await Orders(call.UserId).RefundChargeAsync(call.UserId, call.OrderId, cancellationToken);
        return new SagaCallResult(result.Outcome);
    }

    public async Task<SagaCallResult> FinishUnflownAsync(FinishUnflownCall call, CancellationToken cancellationToken)
    {
        var result = await Orders(call.UserId).FinishUnflownAsync(new FinishRequest
        {
            UserId = call.UserId,
            OrderId = call.OrderId,
            DestX = call.DestX,
            DestY = call.DestY,
            PriceCents = call.PriceCents,
            Status = call.Status,
            Reason = call.Reason,
            FailedStep = call.FailedStep,
        }, cancellationToken);
        return new SagaCallResult(result.Outcome);
    }

    public async Task<SagaCallResult> AbortAsync(AbortCall call, CancellationToken cancellationToken)
    {
        var result = await Drones(call.ZoneId).AbortAsync(call.OrderId, call.ClosureId, cancellationToken);
        return new SagaCallResult(result.Outcome) { AbortK = result.K };
    }

    public async Task<SagaCallResult> StormRefundAsync(StormRefundCall call, CancellationToken cancellationToken)
    {
        var result = await Orders(call.UserId).StormRefundAsync(call.UserId, call.OrderId, cancellationToken);
        return new SagaCallResult(result.Outcome);
    }

    private IOrderService Orders(string userId) =>
        _proxies.OrderService<IOrderService>(PartitionKeyHelper.ForAccount(userId));

    private IDroneService Drones(string zoneId) => _proxies.DroneZone<IDroneService>(zoneId);

    private IAirspaceService Airspace(string sectorId) =>
        _proxies.Airspace<IAirspaceService>(PartitionKeyHelper.ForSector(sectorId));
}
