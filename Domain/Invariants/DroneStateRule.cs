namespace Domain;

/// <summary>
/// Pravilo 2, DroneState (db.md 11): stanje drona se slaže sa njegovim poljima, sa <c>assignments</c>
/// i sa <c>flights</c>; svaki let InFlight ima svoj dron InFlight; isti OrderId nije na dva drona, a
/// dron nema dvije Active dodjele.
/// </summary>
public sealed class DroneStateRule : IInvariantRule
{
    public ViolationRule Rule => ViolationRule.DroneState;

    public IEnumerable<Violation> Check(SystemSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        foreach (var drone in snapshot.Drones)
        {
            var problem = drone.Status switch
            {
                DroneStatus.Free when drone.OrderId is not null || drone.FreeAtSlot is not null =>
                    $"Free sa OrderId {drone.OrderId ?? "-"} i FreeAtSlot {Text(drone.FreeAtSlot)}",
                DroneStatus.Assigned when !snapshot.Assignments.Any(assignment => IsActiveFor(assignment, drone)) =>
                    $"Assigned za {drone.OrderId ?? "-"} bez Active dodjele za taj OrderId i dron",
                DroneStatus.InFlight when !snapshot.Flights.Any(flight => IsInFlightFor(flight, drone)) =>
                    $"InFlight za {drone.OrderId ?? "-"} bez leta InFlight za taj OrderId i dron",
                DroneStatus.Returning when drone.OrderId is not null || drone.FreeAtSlot is null =>
                    $"Returning sa OrderId {drone.OrderId ?? "-"} i FreeAtSlot {Text(drone.FreeAtSlot)}",
                // FinishReturn oslobađa dron u slotu FreeAtSlot; jedan slot je ostavljen pozadinskoj petlji.
                DroneStatus.Returning when drone.FreeAtSlot + 1 < snapshot.CurrentSlot =>
                    $"Returning sa FreeAtSlot {drone.FreeAtSlot}, a tekući slot je {snapshot.CurrentSlot}",
                _ => null,
            };
            if (problem is not null)
                yield return new Violation { Rule = Rule, Subject = drone.DroneId, Details = problem };
        }

        // Obrnuto od provjere drona: let ne smije ostati InFlight kada ga dron više ne izvršava.
        foreach (var flight in snapshot.Flights.Where(flight => flight.State == FlightState.InFlight))
        {
            if (snapshot.Drones.Any(drone => drone.Status == DroneStatus.InFlight && IsInFlightFor(flight, drone)))
                continue;

            var actual = snapshot.Drones.FirstOrDefault(drone => drone.DroneId == flight.DroneId);
            yield return new Violation
            {
                Rule = Rule,
                Subject = flight.OrderId,
                Details = actual is null
                    ? $"let InFlight, a dron {flight.DroneId} ne postoji"
                    : $"let InFlight, a dron {actual.DroneId} je {actual.Status} sa OrderId {actual.OrderId ?? "-"}",
            };
        }

        var sharedOrders = snapshot.Drones
            .Where(drone => drone.OrderId is not null)
            .GroupBy(drone => drone.OrderId!, StringComparer.Ordinal)
            .Where(group => group.Count() > 1);
        foreach (var group in sharedOrders)
        {
            yield return new Violation
            {
                Rule = Rule,
                Subject = group.Key,
                Details = $"ista narudžba na dronovima {string.Join(", ", group.Select(drone => drone.DroneId))}",
            };
        }

        var doubleAssigned = snapshot.Assignments
            .Where(assignment => assignment.State == AssignmentState.Active && assignment.DroneId is not null)
            .GroupBy(assignment => assignment.DroneId!, StringComparer.Ordinal)
            .Where(group => group.Count() > 1);
        foreach (var group in doubleAssigned)
        {
            yield return new Violation
            {
                Rule = Rule,
                Subject = group.Key,
                Details = $"Active dodjele za narudžbe {string.Join(", ", group.Select(assignment => assignment.OrderId))}",
            };
        }
    }

    private static bool IsActiveFor(Assignment assignment, Drone drone) =>
        assignment.State == AssignmentState.Active
        && assignment.OrderId == drone.OrderId
        && assignment.DroneId == drone.DroneId;

    private static bool IsInFlightFor(Flight flight, Drone drone) =>
        flight.State == FlightState.InFlight
        && flight.OrderId == drone.OrderId
        && flight.DroneId == drone.DroneId;

    private static string Text(long? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-";
}
