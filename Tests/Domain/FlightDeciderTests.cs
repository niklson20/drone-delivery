using Domain;
using Xunit;

namespace Tests;

/// <summary>Odluka leta u petlji DroneService-a (zadatak 4.4, tech.md 6.3, T3).</summary>
[Trait("Zadatak", "4.4")]
public sealed class FlightDeciderTests
{
    private const long S0 = 29957041;

    // Ruta do (4, 4) iz baze (2, 2): d = 4.
    private static readonly string[] Route = RoutePlanner.Plan(new Sector(4, 4)).Plan!.SectorIds();

    [Fact]
    public void SectorsAreCheckedInOrderEachForSlotS0PlusKMinus1()
    {
        var flight = TakenOff();
        var checks = new List<(long CurrentSlot, FlightDecision.CheckSector Check)>();

        // Otkucaj u svakom slotu leta, kao petlja kojoj nijedan slot nije promakao.
        for (var slot = S0; slot < S0 + Route.Length; slot++)
            flight = Tick(flight, slot, checks);

        Assert.Equal(Route.Length - 1, checks.Count);
        for (var i = 0; i < checks.Count; i++)
        {
            var k = i + 2;
            var (currentSlot, check) = checks[i];
            Assert.Equal(k, check.K);
            Assert.Equal(Route[k - 1], check.SectorId);
            Assert.Equal(S0 + k - 1, check.Slot);

            // Sektor se provjerava tek kada njegov slot počne, i to u tom slotu.
            Assert.Equal(check.Slot, currentSlot);
        }

        Assert.Equal(Expected(Route.Length), flight.Visited);
    }

    [Fact]
    public void SectorIsNotCheckedBeforeItsSlotStarts()
    {
        var flight = TakenOff();

        // Prvi sektor je upisan pri polijetanju, a drugi se ne provjerava dok traje s0.
        Assert.IsType<FlightDecision.Wait>(FlightDecider.Next(flight, S0));
        Assert.IsType<FlightDecision.CheckSector>(FlightDecider.Next(flight, S0 + 1));
    }

    [Fact]
    public void AfterTwoMissedSlotsBothSectorsAreCheckedInSameTick()
    {
        var flight = TakenOff();
        var checks = new List<(long CurrentSlot, FlightDecision.CheckSector Check)>();

        // Petlja nije radila u slotovima s0 + 1 i s0 + 2 (npr. failover), pa se oba sektora provjeravaju
        // u jednom otkucaju u slotu s0 + 2, svaki za svoj slot.
        flight = Tick(flight, S0 + 2, checks);

        Assert.Equal([(2, S0 + 1), (3, S0 + 2)], checks.Select(c => (c.Check.K, c.Check.Slot)));
        Assert.All(checks, c => Assert.Equal(S0 + 2, c.CurrentSlot));
        Assert.Equal(Expected(3), flight.Visited);

        // Četvrti sektor čeka svoj slot.
        Assert.IsType<FlightDecision.Wait>(FlightDecider.Next(flight, S0 + 2));
    }

    [Fact]
    public void DeliveryOnlyWhenAllSectorsVisitedAndSlotIsAtLeastS0PlusD()
    {
        var distance = Route.Length;
        var allVisited = TakenOff() with { Visited = Expected(distance) };

        // Svi sektori prođeni, ali posljednji slot leta još traje.
        Assert.IsType<FlightDecision.Wait>(FlightDecider.Next(allVisited, S0 + distance - 1));
        Assert.IsType<FlightDecision.Deliver>(FlightDecider.Next(allVisited, S0 + distance));
        Assert.IsType<FlightDecision.Deliver>(FlightDecider.Next(allVisited, S0 + distance + 3));

        // Slot s0 + d je počeo, ali posljednji sektor još nije upisan: prvo provjera, ne isporuka.
        var oneMissing = TakenOff() with { Visited = Expected(distance - 1) };
        var check = Assert.IsType<FlightDecision.CheckSector>(FlightDecider.Next(oneMissing, S0 + distance));
        Assert.Equal(distance, check.K);
    }

    [Fact]
    public void OneSectorRouteIsDeliveredFromS0Plus1()
    {
        var route = RoutePlanner.Plan(new Sector(3, 2)).Plan!.SectorIds();
        var flight = TakenOff(route);

        Assert.IsType<FlightDecision.Wait>(FlightDecider.Next(flight, S0));
        Assert.IsType<FlightDecision.Deliver>(FlightDecider.Next(flight, S0 + 1));
    }

    [Theory]
    [InlineData(FlightState.Delivered)]
    [InlineData(FlightState.Aborted)]
    public void FinishedFlightWaits(FlightState state)
    {
        var flight = TakenOff() with { State = state };

        Assert.IsType<FlightDecision.Wait>(FlightDecider.Next(flight, S0 + 10));
        Assert.Null(FlightDecider.EnterSector(flight, 2));
    }

    [Fact]
    public void EnterSectorAddsKthSectorOnlyWhenVisitedHasKMinus1()
    {
        var flight = TakenOff();

        var entered = FlightDecider.EnterSector(flight, 2);
        Assert.NotNull(entered);
        Assert.Equal(Expected(2), entered.Visited);

        // Isti sektor se ne upisuje dvaput, a sektor se ne preskače.
        Assert.Null(FlightDecider.EnterSector(entered, 2));
        Assert.Null(FlightDecider.EnterSector(flight, 3));
        Assert.Null(FlightDecider.EnterSector(flight, 1));

        // Pročitani let se ne mijenja na mjestu (db.md 1).
        Assert.Equal(Expected(1), flight.Visited);
    }

    /// <summary>Jedan otkucaj petlje: provjere dok ima dospjelih sektora, svaka uz ishod Open.</summary>
    private static Flight Tick(Flight flight, long currentSlot, List<(long, FlightDecision.CheckSector)> checks)
    {
        while (FlightDecider.Next(flight, currentSlot) is FlightDecision.CheckSector check)
        {
            checks.Add((currentSlot, check));
            flight = FlightDecider.EnterSector(flight, check.K)!;
        }

        return flight;
    }

    /// <summary>Let poslije TakeOff: prvi sektor je u <c>Visited</c>, za slot s0 (tech.md 6.2).</summary>
    private static Flight TakenOff(string[]? route = null)
    {
        route ??= Route;
        return new Flight
        {
            OrderId = new string('a', Keys.OrderIdLength),
            DroneId = Keys.DroneId(0, 1),
            Route = route,
            DepartureSlot = S0,
            Visited = [new SectorPass { SectorId = route[0], Slot = S0 }],
            State = FlightState.InFlight,
        };
    }

    /// <summary>Prvih n sektora rute, svaki sa slotom s0 + k − 1.</summary>
    private static SectorPass[] Expected(int n) =>
        Route.Take(n).Select((sectorId, i) => new SectorPass { SectorId = sectorId, Slot = S0 + i }).ToArray();
}
