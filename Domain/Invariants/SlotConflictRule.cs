namespace Domain;

/// <summary>
/// Pravilo 1, SlotConflict (db.md 11): dva leta nemaju isti (SectorId, Slot) u <c>Visited</c>, a svaki
/// par iz <c>Visited</c> ima red u <c>slots</c> sa OrderId tog leta.
/// </summary>
public sealed class SlotConflictRule : IInvariantRule
{
    public ViolationRule Rule => ViolationRule.SlotConflict;

    public IEnumerable<Violation> Check(SystemSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var cells = snapshot.Slots.ToDictionary(cell => Keys.SlotKey(cell.SectorId, cell.Slot), StringComparer.Ordinal);

        // Isti par u Visited dva leta: kršenje se prijavljuje jednom po slotKey-ju, sa svim letovima.
        var passes = snapshot.Flights
            .SelectMany(flight => flight.Visited.Select(pass => (Key: Keys.SlotKey(pass.SectorId, pass.Slot), flight.OrderId)))
            .GroupBy(pass => pass.Key, StringComparer.Ordinal);
        foreach (var group in passes)
        {
            var orderIds = group.Select(pass => pass.OrderId).Distinct(StringComparer.Ordinal).ToArray();
            if (orderIds.Length > 1)
            {
                yield return new Violation
                {
                    Rule = Rule,
                    Subject = group.Key,
                    Details = $"isti par u Visited letova {string.Join(", ", orderIds)}",
                };
            }
        }

        foreach (var flight in snapshot.Flights)
        {
            foreach (var pass in flight.Visited)
            {
                var key = Keys.SlotKey(pass.SectorId, pass.Slot);
                if (cells.TryGetValue(key, out var cell) && cell.OrderId == flight.OrderId)
                    continue;

                yield return new Violation
                {
                    Rule = Rule,
                    Subject = flight.OrderId,
                    Details = cell is null
                        ? $"par {key} iz Visited nema red u slots"
                        : $"par {key} iz Visited: red u slots drži {cell.OrderId ?? "niko"}",
                };
            }
        }
    }
}
