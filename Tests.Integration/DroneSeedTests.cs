using System.Fabric;
using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Imenovane particije i seed DroneService-a (zadatak 3.5). Zona se čita iz imena particije, pa
/// particija <c>zone-{n}</c> mora imati tačno dronove <c>z{n}-d1</c> do <c>z{n}-d3</c>.
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "3.5")]
public sealed class DroneSeedTests
{
    private readonly Proxies _proxies = new(Cluster.CallTimeout);

    public static TheoryData<int> AllZones() => new(Enumerable.Range(0, World.ZoneCount));

    [Fact]
    public async Task DroneServiceHasNamedPartitionsZone0ToZone3()
    {
        using var fabric = Cluster.Connect();
        var partitions = await fabric.QueryManager.GetPartitionListAsync(Proxies.DroneServiceUri);

        var names = partitions
            .Select(p => p.PartitionInformation)
            .Cast<NamedPartitionInformation>()
            .Select(info => info.Name)
            .Order(StringComparer.Ordinal);
        Assert.Equal(Enumerable.Range(0, World.ZoneCount).Select(Keys.ZoneId), names);
    }

    [Fact]
    public async Task SeedGives12FreeDronesEachInPartitionOfItsZone()
    {
        var all = new List<Drone>();
        for (var zone = 0; zone < World.ZoneCount; zone++)
        {
            await SeedAsync(zone);
            var snapshot = await SnapshotAsync(zone);

            // Svaki dron particije je dron njene zone, i nijedan drugi.
            Assert.Equal(Zones.DroneIdsOf(zone), snapshot.Drones.Select(d => d.DroneId).Order(StringComparer.Ordinal));
            all.AddRange(snapshot.Drones);
        }

        Assert.Equal(12, all.Count);
        Assert.Equal(12, all.Select(d => d.DroneId).Distinct().Count());
        Assert.All(all, drone =>
        {
            Assert.Equal(DroneStatus.Free, drone.Status);
            Assert.Null(drone.OrderId);
            Assert.Null(drone.FreeAtSlot);
        });
    }

    [Theory]
    [MemberData(nameof(AllZones))]
    public async Task RepeatedSeedChangesNothing(int zone)
    {
        await SeedAsync(zone);
        var first = await SnapshotAsync(zone);

        await SeedAsync(zone);
        await SeedAsync(zone);
        var second = await SnapshotAsync(zone);

        // Cijeli snimak particije, sa dodjelama i letovima; redoslijed redova nije bitan.
        Assert.Equivalent(first, second, strict: true);
        Assert.Equal(World.DronesPerBase, second.Drones.Length);
    }

    private async Task SeedAsync(int zone)
    {
        var result = await Cluster.RetryAsync(() => Drones(zone).SeedAsync(CancellationToken.None));
        Assert.Equal(SeedOutcome.Ok, result.Outcome);
    }

    private Task<DroneServiceSnapshot> SnapshotAsync(int zone) =>
        Cluster.RetryAsync(() => Drones(zone).GetSnapshotAsync(CancellationToken.None));

    private IDroneService Drones(int zone) => _proxies.DroneZone<IDroneService>(Keys.ZoneId(zone));
}
