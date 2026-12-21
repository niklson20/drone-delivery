namespace Domain;

/// <summary>
/// Šta petlja DroneService-a radi sljedeće sa letom (tech.md 6.3). Vraća je <see cref="FlightDecider.Next"/>.
/// </summary>
public abstract record FlightDecision
{
    private FlightDecision()
    {
    }

    /// <summary>
    /// Provjeri ulazak u k-ti sektor rute za njegov slot s0 + k − 1 (ConfirmEntry), jer je taj slot već počeo.
    /// </summary>
    public sealed record CheckSector(int K, string SectorId, long Slot) : FlightDecision;

    /// <summary>Svi sektori su u <c>Visited</c>, a slot s0 + d je počeo: upiši isporuku.</summary>
    public sealed record Deliver : FlightDecision;

    /// <summary>Nema posla do sljedećeg otkucaja.</summary>
    public sealed record Wait : FlightDecision;
}

/// <summary>
/// Odluka leta kao čista funkcija (tech.md 6.3, T14). Petlja je poziva ponovo poslije svakog upisanog
/// sektora, pa se propušteni slotovi nadoknađuju redom, u istom otkucaju (T3).
/// </summary>
public static class FlightDecider
{
    private static readonly FlightDecision WaitDecision = new FlightDecision.Wait();
    private static readonly FlightDecision DeliverDecision = new FlightDecision.Deliver();

    /// <summary>
    /// Za let u stanju InFlight: provjera sljedećeg sektora k = |Visited| + 1 ako je njegov slot
    /// s0 + k − 1 počeo; isporuka kada su svi sektori u <c>Visited</c> i tekući slot ≥ s0 + d; inače čekanje.
    /// Završen let uvijek čeka.
    /// </summary>
    public static FlightDecision Next(Flight flight, long currentSlot)
    {
        ArgumentNullException.ThrowIfNull(flight);
        if (flight.State != FlightState.InFlight)
            return WaitDecision;

        var distance = flight.Route.Length;
        var visited = flight.Visited.Length;
        if (visited < distance)
        {
            var k = visited + 1;
            var slot = FlightMath.SectorSlot(flight.DepartureSlot, k);
            return currentSlot >= slot
                ? new FlightDecision.CheckSector(k, flight.Route[k - 1], slot)
                : WaitDecision;
        }

        return currentSlot >= FlightMath.DeliverySlot(flight.DepartureSlot, distance)
            ? DeliverDecision
            : WaitDecision;
    }

    /// <summary>
    /// Let sa k-tim sektorom dodatim u <c>Visited</c>, za slot s0 + k − 1 (EnterSector, db.md 5), ili
    /// null ako <c>Visited</c> nema tačno k − 1 sektor ili let nije InFlight. Tako se ni pri
    /// istovremenoj nadoknadi isti sektor ne upisuje dvaput.
    /// </summary>
    public static Flight? EnterSector(Flight flight, int k)
    {
        ArgumentNullException.ThrowIfNull(flight);
        if (flight.State != FlightState.InFlight || k < 1 || k > flight.Route.Length || flight.Visited.Length != k - 1)
            return null;

        var pass = new SectorPass { SectorId = flight.Route[k - 1], Slot = FlightMath.SectorSlot(flight.DepartureSlot, k) };
        return flight with { Visited = [.. flight.Visited, pass] };
    }
}
