using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Snimci svih particija (zadatak 3.10): <c>SnapshotCollector</c> spaja snimke OrderService-a,
/// DroneService-a, AirspaceService-a i, od zadatka 4.3, orkestratora u jedan <c>SystemSnapshot</c>. Test radi seed kao Client
/// (tech.md 4), pa ne zavisi od toga da li je seed već urađen. Računi testnih korisnika su dozvoljeni.
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "3.10")]
public sealed class SnapshotCollectorTests
{
    private readonly Proxies _proxies = new(Cluster.CallTimeout, Cluster.Endpoint);

    [Fact]
    public async Task PartitionKeysAreLowKeysOfAllInt64Partitions()
    {
        using var fabric = Cluster.Connect();
        foreach (var service in new[] { Proxies.OrderServiceUri, Proxies.AirspaceServiceUri, Proxies.OrchestratorUri })
        {
            var partitions = await Cluster.GetInt64PartitionsAsync(fabric, service);
            var keys = await _proxies.Int64PartitionKeysAsync(service);

            Assert.Equal(4, keys.Length);
            Assert.Equal(partitions.Select(p => p.LowKey).Order(), keys);
            Assert.Equal(long.MinValue, keys[0]);
        }
    }

    [Fact]
    [Trait("Zadatak", "4.3")]
    public async Task SnapshotHasAllSeedAccountsAnd12DronesWithoutDuplicates()
    {
        await SeedAsync();

        var clock = Cluster.SlotClock();
        var slotBefore = clock.CurrentSlot;
        var snapshot = await Cluster.RetryAsync(() => new SnapshotCollector(_proxies, clock).CollectAsync(CancellationToken.None));
        var slotAfter = clock.CurrentSlot;

        // Svih 11 računa iz seed-a, svaki tačno jednom; ostali računi su računi testnih korisnika.
        var userIds = snapshot.Accounts.Select(a => a.UserId).ToArray();
        Assert.All(World.UserIds, userId => Assert.Single(userIds, id => id == userId));

        // 12 dronova, po 3 iz svake zone.
        var expectedDrones = Enumerable.Range(0, World.ZoneCount).SelectMany(Zones.DroneIdsOf).Order(StringComparer.Ordinal);
        Assert.Equal(expectedDrones, snapshot.Drones.Select(d => d.DroneId).Order(StringComparer.Ordinal));

        // Nijedan red se ne pojavljuje dva puta: ključ svake kolekcije je jedinstven u cijelom snimku.
        AssertUnique("accounts", snapshot.Accounts.Select(a => a.UserId));
        AssertUnique("orders", snapshot.Orders.Select(o => o.OrderId));
        AssertUnique("ledger", snapshot.Ledger.Select(e => e.TxId));
        AssertUnique("drones", snapshot.Drones.Select(d => d.DroneId));
        AssertUnique("assignments", snapshot.Assignments.Select(a => a.OrderId));
        AssertUnique("flights", snapshot.Flights.Select(f => f.OrderId));
        AssertUnique("slots", snapshot.Slots.Select(s => Keys.SlotKey(s.SectorId, s.Slot)));
        AssertUnique("releases", snapshot.Releases.Select(r => r.Key));
        AssertUnique("closures", snapshot.Closures.Select(c => c.ClosureId));

        // Od zadatka 4.3 snimak uključuje i orkestrator, sa sagama drugih testova. Snimak nije atomski,
        // pa se broj aktivnih saga poredi samo sa brojem saga.
        AssertUnique("sagas", snapshot.Sagas.Select(s => s.OrderId));
        Assert.InRange(snapshot.ActiveSagaCount, 0, snapshot.Sagas.Length);
        Assert.InRange(snapshot.CurrentSlot, slotBefore, slotAfter);
    }

    private async Task SeedAsync()
    {
        foreach (var userId in World.UserIds)
        {
            var result = await Cluster.RetryAsync(() => _proxies
                .OrderService<IOrderService>(PartitionKeyHelper.ForAccount(userId))
                .SeedAccountAsync(userId, World.InitialBalanceOf(userId), CancellationToken.None));
            Assert.Equal(SeedOutcome.Ok, result.Outcome);
        }

        for (var zone = 0; zone < World.ZoneCount; zone++)
        {
            var result = await Cluster.RetryAsync(() => _proxies
                .DroneZone<IDroneService>(Keys.ZoneId(zone))
                .SeedAsync(CancellationToken.None));
            Assert.Equal(SeedOutcome.Ok, result.Outcome);
        }
    }

    private static void AssertUnique(string collection, IEnumerable<string> keys)
    {
        var duplicates = keys.GroupBy(k => k).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        Assert.True(duplicates.Length == 0, $"U {collection} se ponavljaju: {string.Join(", ", duplicates)}");
    }
}
