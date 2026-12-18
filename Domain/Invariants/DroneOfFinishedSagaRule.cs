namespace Domain;

/// <summary>
/// Dodatno pravilo DroneOfFinishedSaga (db.md 11, O2 i O4): dron Assigned ili InFlight, ili dodjela
/// Active, ne smije pripadati narudžbi čija je saga Done.
/// </summary>
/// <remarks>Kršenje drona ima droneId u Subject, a kršenje dodjele orderId, jer je on ključ u <c>assignments</c>.</remarks>
public sealed class DroneOfFinishedSagaRule : IInvariantRule
{
    public ViolationRule Rule => ViolationRule.DroneOfFinishedSaga;

    public IEnumerable<Violation> Check(SystemSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var finished = snapshot.Sagas
            .Where(saga => saga.State == SagaState.Done)
            .Select(saga => saga.OrderId)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var drone in snapshot.Drones)
        {
            if (drone.Status is DroneStatus.Assigned or DroneStatus.InFlight
                && drone.OrderId is { } orderId && finished.Contains(orderId))
            {
                yield return new Violation
                {
                    Rule = Rule,
                    Subject = drone.DroneId,
                    Details = $"dron {drone.Status} za narudžbu {orderId} čija je saga Done",
                };
            }
        }

        foreach (var assignment in snapshot.Assignments)
        {
            if (assignment.State == AssignmentState.Active && finished.Contains(assignment.OrderId))
            {
                yield return new Violation
                {
                    Rule = Rule,
                    Subject = assignment.OrderId,
                    Details = $"dodjela Active, dron {assignment.DroneId ?? "-"}, a saga je Done",
                };
            }
        }
    }
}
