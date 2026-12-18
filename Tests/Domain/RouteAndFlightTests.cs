using Domain;
using Xunit;

namespace Tests;

/// <summary>Ruta, cijena i let (zadatak 2.3, prd.md 4, db.md 10).</summary>
[Trait("Zadatak", "2.3")]
public sealed class RouteAndFlightTests
{
    private const long S0 = 29957041;

    [Fact]
    public void AllDestinationsExceptBasesHaveRouteFromNeighbourOfBaseToDestination()
    {
        var rejected = new List<Sector>();

        foreach (var destination in World.AllSectors)
        {
            var result = RoutePlanner.Plan(destination);
            if (!result.IsOk)
            {
                Assert.Equal(RouteError.BaseSector, result.Error);
                Assert.Null(result.Plan);
                rejected.Add(destination);
                continue;
            }

            var plan = result.Plan!;
            Assert.Null(result.Error);
            Assert.Equal(Zones.Of(destination), plan.Zone);
            Assert.Equal(Zones.BaseOf(plan.Zone), plan.Base);
            Assert.InRange(plan.Distance, 1, 4);
            Assert.Equal(Math.Abs(destination.X - plan.Base.X) + Math.Abs(destination.Y - plan.Base.Y), plan.Distance);
            Assert.Equal(destination, plan.Destination);
            Assert.Equal(World.BasePriceCents + plan.Distance * World.PricePerSectorCents, plan.PriceCents);

            // Svaki korak, počev od baze, ide u susjedni sektor iste zone; prvo po x, pa po y.
            var previous = plan.Base;
            var turnedToY = false;
            foreach (var sector in plan.Route)
            {
                Assert.Equal(1, Math.Abs(sector.X - previous.X) + Math.Abs(sector.Y - previous.Y));
                Assert.Equal(plan.Zone, Zones.Of(sector));
                if (sector.Y != previous.Y)
                    turnedToY = true;
                else
                    Assert.False(turnedToY);
                previous = sector;
            }
        }

        Assert.Equal(World.Bases.OrderBy(s => s.Id), rejected.OrderBy(s => s.Id));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(10, 3)]
    public void OutsideGridIsRejected(int x, int y)
    {
        var result = RoutePlanner.Plan(new Sector(x, y));

        Assert.False(result.IsOk);
        Assert.Null(result.Plan);
        Assert.Equal(RouteError.OutOfGrid, result.Error);
    }

    [Fact]
    public void HotSpotRouteAndPriceAreAsInPrd()
    {
        var plan = RoutePlanner.Plan(new Sector(4, 3)).Plan!;

        Assert.Equal(0, plan.Zone);
        Assert.Equal(new Sector(2, 2), plan.Base);
        Assert.Equal(new[] { new Sector(3, 2), new Sector(4, 2), new Sector(4, 3) }, plan.Route);
        Assert.Equal(new[] { "3-2", "4-2", "4-3" }, plan.SectorIds());
        Assert.Equal(3, plan.Distance);
        Assert.Equal(390, plan.PriceCents);
    }

    [Fact]
    public void PricesRangeFrom330To420()
    {
        var prices = World.AllSectors.Select(RoutePlanner.Plan).Where(r => r.IsOk).Select(r => r.Plan!.PriceCents).ToArray();

        Assert.Equal(330, prices.Min());
        Assert.Equal(420, prices.Max());
    }

    [Fact]
    public void FlightSlotsMatchExampleInDb()
    {
        Assert.Equal(29957041, FlightMath.SectorSlot(S0, 1));
        Assert.Equal(29957042, FlightMath.SectorSlot(S0, 2));
        Assert.Equal(29957043, FlightMath.SectorSlot(S0, 3));
        Assert.Equal(29957043, FlightMath.LastFlightSlot(S0, 3));
        Assert.Equal(29957044, FlightMath.DeliverySlot(S0, 3));
        Assert.Equal(29957047, FlightMath.FreeAtSlotAfterDelivery(S0, 3));
        Assert.Equal(29957045, FlightMath.FreeAtSlotAfterAbort(S0, 2));
    }

    [Theory]
    [InlineData(60)]
    [InlineData(5)]
    public void ExpectedDeliveryIsStartOfSlotAfterFlight(int slotSeconds)
    {
        var clock = new FakeSlotClock(slotSeconds, DateTime.UnixEpoch);

        Assert.Equal(clock.SlotStart(S0 + 3), FlightMath.ExpectedDeliveryAt(clock, S0, 3));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void SectorCountBelowOneThrows(int value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FlightMath.SectorSlot(S0, value));
        Assert.Throws<ArgumentOutOfRangeException>(() => FlightMath.LastFlightSlot(S0, value));
        Assert.Throws<ArgumentOutOfRangeException>(() => FlightMath.FreeAtSlotAfterDelivery(S0, value));
        Assert.Throws<ArgumentOutOfRangeException>(() => FlightMath.FreeAtSlotAfterAbort(S0, value));
    }
}
