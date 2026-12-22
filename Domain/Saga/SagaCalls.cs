namespace Domain;

// Pozivi učesnika koje SagaDecider traži i ishodi koje SagaRunner vraća u Apply (tech.md 5.5).
// Ne upisuju se u Reliable Collections i ne šalju se preko remoting-a, pa nemaju [DataContract]:
// implementacija ISagaParticipants ih prevodi u zahtjeve iz Contracts. Svaki poziv nosi sve
// argumente, pa ponovljen poziv poslije nepoznatog ishoda šalje tačno iste vrijednosti.

/// <summary>Poziv jednom učesniku sage.</summary>
public abstract record SagaCall;

/// <summary>Korak 1: <c>IOrderService.CreateAndHoldAsync</c>; <paramref name="ForceReject"/> za FailStep 1.</summary>
public sealed record CreateAndHoldCall(
    string OrderId, string UserId, int DestX, int DestY, long PriceCents, bool ForceReject) : SagaCall;

/// <summary><c>IOrderService.SetStatusAsync</c>: u obradi, u letu ili isporučena.</summary>
public sealed record SetStatusCall(string UserId, string OrderId, OrderStatus Status) : SagaCall;

/// <summary>Korak 2: <c>IDroneService.AssignAsync</c> na particiji <paramref name="ZoneId"/>.</summary>
public sealed record AssignCall(string OrderId, string ZoneId) : SagaCall;

/// <summary>
/// Korak 3: <c>IAirspaceService.ReserveAsync</c> za jedan par. <paramref name="DelayBeforeMs"/> je pauza
/// iz testnog režima prije poziva; postoji samo za parove poslije prvog (tech.md 5.2).
/// </summary>
public sealed record ReserveCall(
    string OrderId, string DroneId, int Attempt, string SectorId, long Slot, int? DelayBeforeMs) : SagaCall;

/// <summary><c>IAirspaceService.ReleaseAsync</c> za par pokušaja koji nije uspio, ili u kompenzaciji.</summary>
public sealed record ReleaseSlotCall(string OrderId, int Attempt, string SectorId, long Slot) : SagaCall;

/// <summary>
/// <c>IDroneService.ReleaseAsync</c> na particiji <paramref name="ZoneId"/>. U TakingOff, poslije
/// ConfirmEntry Closed, provjerava da pivot nije pređen (tech.md 6.2); tada <see cref="StormClosureId"/>
/// nosi zatvaranje, koje Apply upisuje u sagu. Učesniku se ne šalje.
/// </summary>
public sealed record ReleaseDroneCall(string OrderId, string ZoneId) : SagaCall
{
    public string? StormClosureId { get; init; }
}

/// <summary>Korak 4: <c>IOrderService.ChargeAsync</c>.</summary>
public sealed record ChargeCall(string UserId, string OrderId, long DepartureSlot) : SagaCall;

/// <summary>Kompenzacija koraka 4: <c>IOrderService.RefundChargeAsync</c> (tech.md 5.3).</summary>
public sealed record RefundChargeCall(string UserId, string OrderId) : SagaCall;

/// <summary>
/// Posljednji korak kompenzacije: <c>IOrderService.FinishUnflownAsync</c> sa konačnim stanjem i razlogom
/// sage. <paramref name="FailedStep"/> postoji samo uz TestFailure; odredište i cijena služe kada
/// narudžba još ne postoji (db.md 4).
/// </summary>
public sealed record FinishUnflownCall(
    string UserId, string OrderId, int DestX, int DestY, long PriceCents,
    OrderStatus Status, StopReason Reason, int? FailedStep) : SagaCall;

/// <summary>Korak 5, prije polijetanja: <c>IAirspaceService.ConfirmEntryAsync</c> za jedan par rute.</summary>
public sealed record ConfirmEntryCall(string OrderId, string SectorId, long Slot) : SagaCall;

/// <summary>Korak 5, pivot: <c>IDroneService.TakeOffAsync</c> na particiji <paramref name="ZoneId"/>.</summary>
public sealed record TakeOffCall(string OrderId, string ZoneId, string[] Route, long DepartureSlot) : SagaCall;

/// <summary>
/// Prekid leta zbog oluje <paramref name="ClosureId"/>: <c>IDroneService.AbortAsync</c> na particiji
/// <paramref name="ZoneId"/> (tech.md 7).
/// </summary>
public sealed record AbortCall(string OrderId, string ZoneId, string ClosureId) : SagaCall;

/// <summary>Povrat novca za prekinut let: <c>IOrderService.StormRefundAsync</c> (tech.md 7).</summary>
public sealed record StormRefundCall(string UserId, string OrderId) : SagaCall;

/// <summary>
/// Poznat ishod poziva: vrijednost enuma ishoda te metode (npr. <see cref="ReserveOutcome.Taken"/>) i
/// podaci koji idu uz nju: droneId uz <see cref="AssignOutcome.Assigned"/>, closureId uz Closed,
/// k uz <see cref="AbortOutcome.Aborted"/>.
/// Izuzetak iz poziva nije ishod; tada Apply se ne poziva, nego se isti poziv ponavlja.
/// </summary>
public sealed record SagaCallResult(Enum Outcome)
{
    public string? DroneId { get; init; }

    public string? ClosureId { get; init; }

    /// <summary>Broj sektora koje je dron prošao prije prekida.</summary>
    public int? AbortK { get; init; }
}
