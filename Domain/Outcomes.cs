namespace Domain;

// Enumi ishoda poziva između servisa (tech.md 4). Poslovni ishod je vrijednost enuma u rezultatu
// iz Contracts, a izuzetak znači samo tehnički problem. U Domain su jer po njima odlučuje
// SagaDecider (tech.md 5.5).

// IDeliveryOrchestrator

/// <summary>Ishod <c>StartAsync</c>.</summary>
public enum StartOutcome
{
    Created,
    Existing,
    KeyConflict,
    InvalidDestination,
}

/// <summary>Ishod <c>RequestCancelAsync</c> (db.md 7).</summary>
public enum RequestCancelOutcome
{
    Accepted,
    NotFound,
    TooLate,
    AlreadyFinished,
}

/// <summary>Ishod <c>NotifyStormAsync</c> i <c>NotifyFlightAsync</c>.</summary>
public enum NotifyOutcome
{
    Recorded,
    Ignored,
}

// IOrderService i IDroneService

/// <summary>Ishod <c>SeedAccountAsync</c> (IOrderService) i <c>SeedAsync</c> (IDroneService).</summary>
public enum SeedOutcome
{
    Ok,
}

// IOrderService

/// <summary>Ishod <c>CreateAndHoldAsync</c>.</summary>
public enum CreateAndHoldOutcome
{
    Held,
    NoFunds,
    TestFailure,
    AlreadyFinished,
}

/// <summary>Ishod <c>SetStatusAsync</c>.</summary>
public enum SetStatusOutcome
{
    Ok,
    NotAllowed,
    NotFound,
}

/// <summary>Ishod <c>ChargeAsync</c>.</summary>
public enum ChargeOutcome
{
    Charged,
    NotProcessing,
}

/// <summary>Ishod <c>RefundChargeAsync</c>.</summary>
public enum RefundChargeOutcome
{
    Ok,
    NotAllowed,
}

/// <summary>Ishod <c>StormRefundAsync</c>.</summary>
public enum StormRefundOutcome
{
    Ok,
    NotAllowed,
}

/// <summary>Ishod <c>FinishUnflownAsync</c>.</summary>
public enum FinishUnflownOutcome
{
    Ok,
    NotAllowed,
}

// IDroneService

/// <summary>Ishod <c>AssignAsync</c>; uz Assigned ide droneId.</summary>
public enum AssignOutcome
{
    Assigned,
    NoDrone,
    AlreadyReleased,
}

/// <summary>Ishod <c>ReleaseAsync</c> u DroneService-u.</summary>
public enum DroneReleaseOutcome
{
    Ok,
    NotAllowed,
}

/// <summary>Ishod <c>TakeOffAsync</c>.</summary>
public enum TakeOffOutcome
{
    Ok,
    TooLate,
    NotAssigned,
}

/// <summary>Ishod <c>AbortAsync</c>; uz Aborted idu k i FreeAtSlot.</summary>
public enum AbortOutcome
{
    Aborted,
    AlreadyDelivered,
    NotFound,
}

// IAirspaceService

/// <summary>Ishod <c>ReserveAsync</c>; uz Closed ide closureId.</summary>
public enum ReserveOutcome
{
    Reserved,
    Taken,
    Closed,
    AlreadyReleased,
    SlotStarted,
}

/// <summary>Ishod <c>ReleaseAsync</c> u AirspaceService-u; uvijek Ok.</summary>
public enum SlotReleaseOutcome
{
    Ok,
}

/// <summary>Ishod <c>ConfirmEntryAsync</c>; uz Closed ide closureId.</summary>
public enum ConfirmEntryOutcome
{
    Open,
    Closed,
    NotReserved,
}

/// <summary>Ishod <c>CloseSectorAsync</c>; uz oba idu FromSlot, ToSlot i broj pogođenih narudžbi.</summary>
public enum CloseSectorOutcome
{
    Closed,
    Existing,
}

/// <summary>Ishod <c>SetStormOutboxPausedAsync</c>.</summary>
public enum SetStormOutboxPausedOutcome
{
    Ok,
    NotTestMode,
}
