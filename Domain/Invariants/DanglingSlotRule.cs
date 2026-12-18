namespace Domain;

/// <summary>
/// Dodatno pravilo DanglingSlot (db.md 11, O2 i O4): red u <c>slots</c> sa OrderId ne smije ostati
/// iza sage koje nema, odbijene ili otkazane sage, vraćene sage za par koji dron nije prošao, isporučene
/// sage za slot koji još nije prošao, niti iza pokušaja koji nije tekući pokušaj sage.
/// </summary>
public sealed class DanglingSlotRule : IInvariantRule
{
    public ViolationRule Rule => ViolationRule.DanglingSlot;

    public IEnumerable<Violation> Check(SystemSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var sagas = snapshot.Sagas.ToDictionary(saga => saga.OrderId, StringComparer.Ordinal);
        var flights = snapshot.Flights.ToDictionary(flight => flight.OrderId, StringComparer.Ordinal);

        foreach (var cell in snapshot.Slots)
        {
            if (cell.OrderId is not { } orderId)
                continue;

            var key = Keys.SlotKey(cell.SectorId, cell.Slot);
            var problem = Problem(cell, orderId, sagas, flights, snapshot.CurrentSlot);
            if (problem is not null)
                yield return new Violation { Rule = Rule, Subject = key, Details = problem };
        }
    }

    private static string? Problem(SlotCell cell, string orderId, Dictionary<string, Saga> sagas,
        Dictionary<string, Flight> flights, long currentSlot)
    {
        if (!sagas.TryGetValue(orderId, out var saga))
            return $"rezervacija narudžbe {orderId} bez sage";

        if (saga.State == SagaState.Done)
        {
            switch (saga.StopStatus)
            {
                case OrderStatus.Rejected or OrderStatus.Cancelled:
                    return $"rezervacija narudžbe {orderId} čija je saga Done sa {saga.StopStatus}";

                case OrderStatus.Refunded when !WasVisited(cell, flights.GetValueOrDefault(orderId)):
                    return $"rezervacija narudžbe {orderId} čija je saga Done sa Refunded, a par nije u Visited";

                // Slot nije prošao dok je tekući ili budući (db.md 6).
                case OrderStatus.Delivered when cell.Slot >= currentSlot:
                    return $"rezervacija narudžbe {orderId} čija je saga Done sa Delivered, a slot nije prošao; tekući slot je {currentSlot}";
            }
        }

        if (cell.Attempt != saga.Attempt)
            return $"rezervacija narudžbe {orderId} iz pokušaja {cell.Attempt?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"}, a tekući pokušaj sage je {saga.Attempt}";

        return null;
    }

    private static bool WasVisited(SlotCell cell, Flight? flight) =>
        flight is not null && flight.Visited.Any(pass => pass.SectorId == cell.SectorId && pass.Slot == cell.Slot);
}
