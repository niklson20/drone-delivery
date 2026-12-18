namespace Domain;

/// <summary>Pravilo 4, ClosedSector (db.md 11): nijedan par iz <c>Visited</c> nema ClosureId u <c>slots</c>.</summary>
public sealed class ClosedSectorRule : IInvariantRule
{
    public ViolationRule Rule => ViolationRule.ClosedSector;

    public IEnumerable<Violation> Check(SystemSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var cells = snapshot.Slots.ToDictionary(cell => Keys.SlotKey(cell.SectorId, cell.Slot), StringComparer.Ordinal);

        foreach (var flight in snapshot.Flights)
        {
            foreach (var pass in flight.Visited)
            {
                var key = Keys.SlotKey(pass.SectorId, pass.Slot);
                if (cells.TryGetValue(key, out var cell) && cell.ClosureId is not null)
                {
                    yield return new Violation
                    {
                        Rule = Rule,
                        Subject = flight.OrderId,
                        Details = $"par {key} iz Visited je zatvoren, closureId {cell.ClosureId}",
                    };
                }
            }
        }
    }
}
