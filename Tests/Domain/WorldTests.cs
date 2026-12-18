using Domain;
using Xunit;

namespace Tests;

/// <summary>Svijet, sektori i zone (zadatak 2.1).</summary>
[Trait("Zadatak", "2.1")]
public sealed class WorldTests
{
    public static TheoryData<int> AllZones() => new(Enumerable.Range(0, World.ZoneCount));

    [Fact]
    public void GridHas100DistinctSectors()
    {
        Assert.Equal(100, World.AllSectors.Count);
        Assert.Equal(100, World.AllSectors.Distinct().Count());
        Assert.All(World.AllSectors, sector => Assert.True(sector.IsInGrid));
    }

    [Theory]
    [MemberData(nameof(AllZones))]
    public void EachZoneHas25SectorsAndItsBase(int zone)
    {
        var sectors = Zones.SectorsOf(zone);

        Assert.Equal(25, sectors.Length);
        Assert.All(sectors, sector => Assert.Equal(zone, Zones.Of(sector)));
        Assert.Contains(Zones.BaseOf(zone), sectors);
        Assert.Equal(zone, Zones.Of(Zones.BaseOf(zone)));
    }

    [Fact]
    public void ZonesCoverTheGridWithoutOverlap()
    {
        var all = Enumerable.Range(0, World.ZoneCount).SelectMany(Zones.SectorsOf).ToArray();

        Assert.Equal(100, all.Length);
        Assert.Equal(World.AllSectors.OrderBy(s => s.Id), all.OrderBy(s => s.Id));
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(4, 4, 0)]
    [InlineData(5, 0, 1)]
    [InlineData(9, 4, 1)]
    [InlineData(0, 5, 2)]
    [InlineData(4, 9, 2)]
    [InlineData(5, 5, 3)]
    [InlineData(9, 9, 3)]
    [InlineData(4, 3, 0)]
    public void ZoneOfSector(int x, int y, int zone) =>
        Assert.Equal(zone, Zones.Of(new Sector(x, y)));

    [Fact]
    public void BasesAreAsInPrd()
    {
        Assert.Equal(
            new[] { new Sector(2, 2), new Sector(7, 2), new Sector(2, 7), new Sector(7, 7) },
            Enumerable.Range(0, World.ZoneCount).Select(Zones.BaseOf));
    }

    [Fact]
    public void SectorIdAndParseRoundTripForAll100Sectors()
    {
        Assert.All(World.AllSectors, sector =>
        {
            Assert.True(Sector.TryParse(sector.Id, out var parsed));
            Assert.Equal(sector, parsed);
            Assert.Equal(sector, Sector.Parse(sector.Id));
        });
    }

    [Fact]
    public void SectorIdHasFormXDashY() => Assert.Equal("4-3", new Sector(4, 3).Id);

    [Theory]
    [InlineData("10-0")]
    [InlineData("a-1")]
    [InlineData("4_3")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("-1-0")]
    [InlineData("04-3")]
    [InlineData("4-3-1")]
    [InlineData(" 4-3")]
    [InlineData("4-")]
    [InlineData("+4-3")]
    public void InvalidSectorIdsDoNotParse(string? id)
    {
        Assert.False(Sector.TryParse(id, out _));
        Assert.Throws<FormatException>(() => Sector.Parse(id!));
    }

    [Fact]
    public void DroneIdsOfZone0()
    {
        Assert.Equal(new[] { "z0-d1", "z0-d2", "z0-d3" }, Zones.DroneIdsOf(0));
    }

    [Fact]
    public void DroneIdsAreDistinctAcrossZones()
    {
        var ids = Enumerable.Range(0, World.ZoneCount).SelectMany(Zones.DroneIdsOf).ToArray();

        Assert.Equal(12, ids.Length);
        Assert.Equal(12, ids.Distinct().Count());
    }

    [Theory]
    [MemberData(nameof(AllZones))]
    public void PartitionNameIsZoneN(int zone) =>
        Assert.Equal($"zone-{zone}", Zones.PartitionName(zone));

    [Theory]
    [Trait("Zadatak", "3.5")]
    [MemberData(nameof(AllZones))]
    public void ZoneIsReadBackFromPartitionName(int zone) =>
        Assert.Equal(zone, Zones.OfPartitionName(Zones.PartitionName(zone)));

    [Theory]
    [Trait("Zadatak", "3.5")]
    [InlineData("zone-4")]
    [InlineData("zone--1")]
    [InlineData("Zone-0")]
    [InlineData("zone-00")]
    [InlineData("zone-0 ")]
    [InlineData("0")]
    public void UnknownPartitionNameThrows(string partitionName) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Zones.OfPartitionName(partitionName));

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    public void UnknownZoneThrows(int zone)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Zones.BaseOf(zone));
        Assert.Throws<ArgumentOutOfRangeException>(() => Zones.SectorsOf(zone));
        Assert.Throws<ArgumentOutOfRangeException>(() => Zones.DroneIdsOf(zone));
        Assert.Throws<ArgumentOutOfRangeException>(() => Zones.PartitionName(zone));
    }

    [Fact]
    public void ZoneOfSectorOutsideGridThrows() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Zones.Of(new Sector(10, 3)));

    [Fact]
    public void UsersAndInitialBalances()
    {
        Assert.Equal(Enumerable.Range(0, 11).Select(i => $"user{i}"), World.UserIds);
        Assert.Equal(100, World.InitialBalanceOf("user0"));
        Assert.All(World.UserIds.Skip(1), userId => Assert.Equal(10_000, World.InitialBalanceOf(userId)));
        Assert.Throws<ArgumentOutOfRangeException>(() => World.InitialBalanceOf("user11"));
    }

    [Fact]
    public void PriceConstantsGive330To420Cents()
    {
        Assert.Equal(330, World.BasePriceCents + 1 * World.PricePerSectorCents);
        Assert.Equal(420, World.BasePriceCents + 4 * World.PricePerSectorCents);
    }
}
