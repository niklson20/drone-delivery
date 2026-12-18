using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Dodjela i oslobađanje drona (zadatak 3.6, db.md 5). Dronovi se zaključavaju istim redom, pa
/// istovremene dodjele dobijaju različite dronove, a dodjela se ne briše poslije oslobađanja.
/// Svaki test na početku provjeri da zona ima 3 slobodna drona, a na kraju oslobodi sve svoje
/// dodjele (cjelina 3, „Kako se provjerava").
/// Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "3.6")]
public sealed class DroneAssignmentTests
{
    private const int ConcurrentAssigns = 10;

    /// <summary>Zona testova sa jednom dodjelom.</summary>
    private const int Zone = 0;

    private readonly Proxies _proxies = new(Cluster.CallTimeout);

    public static TheoryData<int> AllZones() => new(Enumerable.Range(0, World.ZoneCount));

    [Theory]
    [MemberData(nameof(AllZones))]
    public async Task OfTenConcurrentAssignsExactlyThreeGetDifferentDrones(int zone)
    {
        await AssertZoneHasThreeFreeDronesAsync(zone);
        var orderIds = Enumerable.Range(0, ConcurrentAssigns).Select(_ => NewOrderId()).ToArray();

        try
        {
            // Svi pozivi kreću odjednom. Assign je idempotentan (db.md 1), pa se poziv koji ne
            // uspije zbog isteka zaključavanja smije ponoviti.
            var results = await Task.WhenAll(orderIds.Select(orderId => Task.Run(() =>
                Cluster.RetryAsync(() => Drones(zone).AssignAsync(orderId, CancellationToken.None)))));

            var assigned = results.Where(r => r.Outcome == AssignOutcome.Assigned).ToArray();
            Assert.Equal(World.DronesPerBase, assigned.Length);
            Assert.Equal(ConcurrentAssigns - World.DronesPerBase, results.Count(r => r.Outcome == AssignOutcome.NoDrone));
            Assert.All(results.Where(r => r.Outcome == AssignOutcome.NoDrone), r => Assert.Null(r.DroneId));

            // Tri različita drona, i to upravo dronovi ove zone.
            Assert.Equal(Zones.DroneIdsOf(zone), assigned.Select(r => r.DroneId!).Order(StringComparer.Ordinal));

            // Snimak se slaže sa ishodima: svaki dodijeljen dron je Assigned za svoju narudžbu,
            // a NoDrone nije ništa upisao.
            var snapshot = await SnapshotAsync(zone);
            for (var i = 0; i < orderIds.Length; i++)
            {
                var assignment = snapshot.Assignments.SingleOrDefault(a => a.OrderId == orderIds[i]);
                if (results[i].Outcome == AssignOutcome.NoDrone)
                {
                    Assert.Null(assignment);
                    continue;
                }

                Assert.NotNull(assignment);
                Assert.Equal(AssignmentState.Active, assignment.State);
                Assert.Equal(results[i].DroneId, assignment.DroneId);

                var drone = Assert.Single(snapshot.Drones, d => d.DroneId == results[i].DroneId);
                Assert.Equal(DroneStatus.Assigned, drone.Status);
                Assert.Equal(orderIds[i], drone.OrderId);
                Assert.Null(drone.FreeAtSlot);
            }
        }
        finally
        {
            await ReleaseAllAsync(zone, orderIds);
        }

        await AssertZoneHasThreeFreeDronesAsync(zone);
    }

    [Fact]
    public async Task RepeatedAssignReturnsSameDrone()
    {
        await AssertZoneHasThreeFreeDronesAsync(Zone);
        var orderId = NewOrderId();

        try
        {
            var first = await AssignAsync(Zone, orderId);
            Assert.Equal(AssignOutcome.Assigned, first.Outcome);
            Assert.NotNull(first.DroneId);

            for (var i = 0; i < 3; i++)
                Assert.Equal(first, await AssignAsync(Zone, orderId));

            // Ponovljen Assign nije zauzeo drugi dron.
            var snapshot = await SnapshotAsync(Zone);
            var drone = Assert.Single(snapshot.Drones, d => d.OrderId == orderId);
            Assert.Equal(first.DroneId, drone.DroneId);
            Assert.Equal(World.DronesPerBase - 1, snapshot.Drones.Count(d => d.Status == DroneStatus.Free));
            Assert.Single(snapshot.Assignments, a => a.OrderId == orderId);
        }
        finally
        {
            await ReleaseAllAsync(Zone, [orderId]);
        }

        await AssertZoneHasThreeFreeDronesAsync(Zone);
    }

    [Fact]
    public async Task AssignAfterReleaseIsAlreadyReleasedAndDroneStaysFree()
    {
        await AssertZoneHasThreeFreeDronesAsync(Zone);
        var orderId = NewOrderId();

        try
        {
            var assigned = await AssignAsync(Zone, orderId);
            Assert.Equal(AssignOutcome.Assigned, assigned.Outcome);

            Assert.Equal(DroneReleaseOutcome.Ok, (await ReleaseAsync(Zone, orderId)).Outcome);
            // Ponovljen Release ništa ne mijenja.
            Assert.Equal(DroneReleaseOutcome.Ok, (await ReleaseAsync(Zone, orderId)).Outcome);

            var late = await AssignAsync(Zone, orderId);
            Assert.Equal(AssignOutcome.AlreadyReleased, late.Outcome);
            Assert.Null(late.DroneId);

            var snapshot = await SnapshotAsync(Zone);
            var assignment = Assert.Single(snapshot.Assignments, a => a.OrderId == orderId);
            Assert.Equal(AssignmentState.Released, assignment.State);
            Assert.Equal(assigned.DroneId, assignment.DroneId);

            var drone = Assert.Single(snapshot.Drones, d => d.DroneId == assigned.DroneId);
            Assert.Equal(DroneStatus.Free, drone.Status);
            Assert.Null(drone.OrderId);
            Assert.Null(drone.FreeAtSlot);
        }
        finally
        {
            await ReleaseAllAsync(Zone, [orderId]);
        }

        await AssertZoneHasThreeFreeDronesAsync(Zone);
    }

    [Fact]
    public async Task ReleaseBeforeAssignLeavesTraceAndLaterAssignIsAlreadyReleased()
    {
        await AssertZoneHasThreeFreeDronesAsync(Zone);
        var orderId = NewOrderId();

        try
        {
            Assert.Equal(DroneReleaseOutcome.Ok, (await ReleaseAsync(Zone, orderId)).Outcome);

            // Trag: dodjela Released bez drona (db.md 5).
            var trace = Assert.Single((await SnapshotAsync(Zone)).Assignments, a => a.OrderId == orderId);
            Assert.Equal(AssignmentState.Released, trace.State);
            Assert.Null(trace.DroneId);

            // Ponovljen Release ne mijenja trag.
            Assert.Equal(DroneReleaseOutcome.Ok, (await ReleaseAsync(Zone, orderId)).Outcome);

            var late = await AssignAsync(Zone, orderId);
            Assert.Equal(AssignOutcome.AlreadyReleased, late.Outcome);
            Assert.Null(late.DroneId);

            var snapshot = await SnapshotAsync(Zone);
            Assert.Equal(trace, Assert.Single(snapshot.Assignments, a => a.OrderId == orderId));
            Assert.DoesNotContain(snapshot.Drones, d => d.OrderId == orderId);
        }
        finally
        {
            await ReleaseAllAsync(Zone, [orderId]);
        }

        await AssertZoneHasThreeFreeDronesAsync(Zone);
    }

    /// <summary>Seed zone (idempotentan, db.md 12), pa provjera da su sva 3 drona slobodna.</summary>
    private async Task AssertZoneHasThreeFreeDronesAsync(int zone)
    {
        var seed = await Cluster.RetryAsync(() => Drones(zone).SeedAsync(CancellationToken.None));
        Assert.Equal(SeedOutcome.Ok, seed.Outcome);

        var snapshot = await SnapshotAsync(zone);
        Assert.Equal(Zones.DroneIdsOf(zone),
            snapshot.Drones.Where(d => d.Status == DroneStatus.Free).Select(d => d.DroneId).Order(StringComparer.Ordinal));
    }

    /// <summary>Oslobađa sve dodjele testa; za narudžbu bez dodjele Release samo ostavlja trag.</summary>
    private async Task ReleaseAllAsync(int zone, IEnumerable<string> orderIds)
    {
        foreach (var orderId in orderIds)
            Assert.Equal(DroneReleaseOutcome.Ok, (await ReleaseAsync(zone, orderId)).Outcome);
    }

    private Task<AssignResult> AssignAsync(int zone, string orderId) =>
        Cluster.RetryAsync(() => Drones(zone).AssignAsync(orderId, CancellationToken.None));

    private Task<DroneReleaseResult> ReleaseAsync(int zone, string orderId) =>
        Cluster.RetryAsync(() => Drones(zone).ReleaseAsync(orderId, CancellationToken.None));

    private Task<DroneServiceSnapshot> SnapshotAsync(int zone) =>
        Cluster.RetryAsync(() => Drones(zone).GetSnapshotAsync(CancellationToken.None));

    /// <summary>orderId koji nijedan drugi test ne koristi, iz novog GUID-a (cjelina 3, „Kako se provjerava").</summary>
    private static string NewOrderId() => Keys.OrderId(Cluster.NewTestUserId(), Guid.NewGuid().ToString("N"));

    private IDroneService Drones(int zone) => _proxies.DroneZone<IDroneService>(Keys.ZoneId(zone));
}
