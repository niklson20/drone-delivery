using System.Fabric;
using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Prvi integracioni test (zadatak 1.8, u obliku iz 3.1): rezervacija upisana u AirspaceService
/// preživljava pad primarne replike. Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "1.8")]
[Trait("Zadatak", "3.1")]
public sealed class ReservationFailoverTests
{
    private const string SectorId = "4-3";

    private const int TargetReplicaSetSize = 3;

    [Fact]
    public async Task ReservationSurvivesPrimaryReplicaRestart()
    {
        using var fabric = Cluster.Connect();
        var proxies = new Proxies(Cluster.CallTimeout);
        var clock = Cluster.SlotClock();
        var partitionKey = PartitionKeyHelper.ForSector(SectorId);

        // Daleko budući slot (cjelina 3, „Kako se provjerava"), sa slučajnim pomakom,
        // da se ponovljena pokretanja ne sretnu u istom paru (sektor, slot).
        var request = new ReserveRequest
        {
            OrderId = Guid.NewGuid().ToString("N"),
            DroneId = "z0-d1",
            Attempt = 1,
            SectorId = SectorId,
            Slot = clock.CurrentSlot + 1000 + Random.Shared.Next(1_000_000),
        };
        var expected = new SlotCell
        {
            SectorId = request.SectorId,
            Slot = request.Slot,
            OrderId = request.OrderId,
            DroneId = request.DroneId,
            Attempt = request.Attempt,
        };

        var partitionId = await Cluster.GetPartitionIdAsync(fabric, Proxies.AirspaceServiceUri, partitionKey);

        // Prethodno pokretanje je možda upravo oborilo repliku: čeka se da se particija oporavi.
        await Cluster.WaitUntilAsync(
            async () => Cluster.IsStable(await Cluster.GetReplicasAsync(fabric, partitionId), TargetReplicaSetSize),
            "particija ima spremnu primarnu i dvije sekundarne replike");

        // Ponovljen Reserve iste narudžbe i pokušaja vraća Reserved, pa je ponavljanje bezbjedno.
        var reserve = await Cluster.RetryAsync(() =>
            proxies.Airspace<IAirspaceService>(partitionKey).ReserveAsync(request, CancellationToken.None));
        Assert.Equal(ReserveOutcome.Reserved, reserve.Outcome);

        var primaryBefore = Cluster.ReadyPrimary(await Cluster.GetReplicasAsync(fabric, partitionId))
                            ?? throw new InvalidOperationException("Particija nema spremnu primarnu repliku.");

        var selector = ReplicaSelector.PrimaryOf(
            PartitionSelector.PartitionKeyOf(Proxies.AirspaceServiceUri, partitionKey));
        var restart = await fabric.FaultManager.RestartReplicaAsync(selector, CompletionMode.DoNotVerify);

        Assert.Equal(partitionId, restart.SelectedReplica.SelectedPartition.PartitionId);
        Assert.Equal(primaryBefore.Id, restart.SelectedReplica.ReplicaOrInstanceId);

        // Novi proksi, da se adresa primarne replike razriješi ponovo.
        var snapshot = await Cluster.RetryAsync(() =>
            proxies.Airspace<IAirspaceService>(partitionKey).GetSnapshotAsync(CancellationToken.None));

        Assert.Contains(expected, snapshot.Slots);

        // Pad primarne replike znači failover: spremna primarna mora biti druga replika.
        // Uslov ne prolazi ako replika nije pala, pa test dokazuje da je pada zaista bilo.
        await Cluster.WaitUntilAsync(async () =>
        {
            var primaryAfter = Cluster.ReadyPrimary(await Cluster.GetReplicasAsync(fabric, partitionId));
            return primaryAfter is not null && primaryAfter.Id != primaryBefore.Id;
        }, $"spremna primarna replika više nije {primaryBefore.Id}");
    }
}
