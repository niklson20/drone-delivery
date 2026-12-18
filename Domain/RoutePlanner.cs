namespace Domain;

/// <summary>Razlog zbog kojeg se do odredišta ne može planirati ruta (tech.md 2.1).</summary>
public enum RouteError
{
    /// <summary>Odredište nije u mreži 10 × 10.</summary>
    OutOfGrid,

    /// <summary>Odredište je baza svoje zone, pa ruta nema nijedan sektor.</summary>
    BaseSector,
}

/// <summary>
/// Plan dostave: zona i baza odredišta, sektori rute redom, d i cijena u centima (prd.md 4).
/// Ruta obuhvata sve sektore poslije baze, uključujući odredište.
/// </summary>
public sealed record RoutePlan(int Zone, Sector Base, IReadOnlyList<Sector> Route, long PriceCents)
{
    /// <summary>Dužina rute d = |Δx| + |Δy|, od 1 do 4.</summary>
    public int Distance => Route.Count;

    /// <summary>Odredište, posljednji sektor rute.</summary>
    public Sector Destination => Route[^1];

    /// <summary>sectorId-jevi rute redom, kao novi niz (npr. za <c>Flight.Route</c>).</summary>
    public string[] SectorIds() => Route.Select(sector => sector.Id).ToArray();
}

/// <summary>Plan ili greška: tačno jedno od ta dva je postavljeno.</summary>
public readonly record struct RouteResult(RoutePlan? Plan, RouteError? Error)
{
    public bool IsOk => Plan is not null;
}

/// <summary>
/// Ruta polazi iz baze zone odredišta i ide prvo po x, pa po y (prd.md 4).
/// Cijena je 300 + 30 · d centi (tech.md 2.1).
/// </summary>
public static class RoutePlanner
{
    public static RouteResult Plan(Sector destination)
    {
        if (!destination.IsInGrid)
            return new RouteResult(null, RouteError.OutOfGrid);

        var zone = Zones.Of(destination);
        var start = Zones.BaseOf(zone);
        if (destination == start)
            return new RouteResult(null, RouteError.BaseSector);

        var route = new List<Sector>();
        var x = start.X;
        var y = start.Y;
        while (x != destination.X)
        {
            x += Math.Sign(destination.X - x);
            route.Add(new Sector(x, y));
        }
        while (y != destination.Y)
        {
            y += Math.Sign(destination.Y - y);
            route.Add(new Sector(x, y));
        }

        var price = World.BasePriceCents + route.Count * World.PricePerSectorCents;
        return new RouteResult(new RoutePlan(zone, start, route.AsReadOnly(), price), null);
    }
}
