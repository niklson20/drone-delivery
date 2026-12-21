using Domain;
using Microsoft.Extensions.Logging;

namespace DeliveryOrchestrator;

/// <summary>
/// <see cref="ISagaLog"/> strukturiranim <c>ILogger</c> pozivima (tech.md 5.5 i 10): uvijek orderId,
/// stanje sage i pokušaj. Saga ne sadrži stanje računa, a iznosi se ne upisuju.
/// </summary>
internal sealed class SagaLog : ISagaLog
{
    private readonly ILogger _logger;

    public SagaLog(ILogger logger)
    {
        _logger = logger;
    }

    public void StateSaved(Saga saga) =>
        _logger.LogInformation(
            "Saga {OrderId} upisana: stanje {State}, pokušaj {Attempt}, s0 {DepartureSlot}, kompenzacija {CompensationStep}, kraj {StopStatus} {StopReason}",
            saga.OrderId, saga.State, saga.Attempt, saga.DepartureSlot, saga.CompensationStep, saga.StopStatus, saga.StopReason);

    public void StepFailed(string orderId, Saga? saga, SagaCall? call, int failures, bool isError, Exception exception) =>
        _logger.Log(isError ? LogLevel.Error : LogLevel.Warning, exception,
            "Saga {OrderId}: nepoznat ishod koraka, stanje {State}, pokušaj {Attempt}, poziv {Call}, uzastopno {Failures}",
            orderId, saga?.State, saga?.Attempt, call?.GetType().Name, failures);

    public void Unexpected(string orderId, Saga? saga, string problem) =>
        _logger.LogError(
            "Saga {OrderId}: nemoguć ishod, stanje {State}, pokušaj {Attempt}: {Problem}",
            orderId, saga?.State, saga?.Attempt, problem);

    public void LoopFailed(Exception exception) =>
        _logger.LogWarning(exception, "Čitanje aktivnih saga nije uspjelo; ponavlja se u sljedećem otkucaju");
}
