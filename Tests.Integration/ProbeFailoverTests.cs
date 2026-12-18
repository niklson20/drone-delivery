using System.Fabric;
using Contracts;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Prvi integracioni test (zadatak 1.8): vrijednost upisana u <see cref="IProbeService"/> preživljava
/// pad primarne replike. Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "1.8")]
public sealed class ProbeFailoverTests
{
    // Bilo koja Int64 vrijednost bira jednu od 4 particije AirspaceService-a (tech.md 2.2).
    // PartitionKeyHelper dolazi u cjelini 2, a proba ionako prima ključ od pozivaoca (1.5).
    private const long PartitionKey = 1_800_000_000_000_000_000L;

    private const int TargetReplicaSetSize = 3;

    [Fact]
    public async Task ValueSurvivesPrimaryReplicaRestart()
    {
        using var fabric = Cluster.Connect();
        var proxies = new Proxies(Cluster.CallTimeout);
        var name = $"zadatak-1.8-{Guid.NewGuid():N}";
        var value = Guid.NewGuid().ToString("N");

        var partitionId = await Cluster.GetPartitionIdAsync(fabric, Proxies.AirspaceServiceUri, PartitionKey);

        // Prethodno pokretanje je možda upravo oborilo repliku: čeka se da se particija oporavi.
        await Cluster.WaitUntilAsync(
            async () => Cluster.IsStable(await Cluster.GetReplicasAsync(fabric, partitionId), TargetReplicaSetSize),
            "particija ima spremnu primarnu i dvije sekundarne replike");

        await Cluster.RetryAsync(() =>
            proxies.Airspace<IProbeService>(PartitionKey).PutAsync(name, value, CancellationToken.None));

        var primaryBefore = Cluster.ReadyPrimary(await Cluster.GetReplicasAsync(fabric, partitionId))
                            ?? throw new InvalidOperationException("Particija nema spremnu primarnu repliku.");

        var selector = ReplicaSelector.PrimaryOf(
            PartitionSelector.PartitionKeyOf(Proxies.AirspaceServiceUri, PartitionKey));
        var restart = await fabric.FaultManager.RestartReplicaAsync(selector, CompletionMode.DoNotVerify);

        Assert.Equal(partitionId, restart.SelectedReplica.SelectedPartition.PartitionId);
        Assert.Equal(primaryBefore.Id, restart.SelectedReplica.ReplicaOrInstanceId);

        // Novi proksi, da se adresa primarne replike razriješi ponovo.
        var read = await Cluster.RetryAsync(() =>
            proxies.Airspace<IProbeService>(PartitionKey).GetAsync(name, CancellationToken.None));

        Assert.Equal(value, read);

        // Pad primarne replike znači failover: spremna primarna mora biti druga replika.
        // Uslov ne prolazi ako replika nije pala, pa test dokazuje da je pada zaista bilo.
        await Cluster.WaitUntilAsync(async () =>
        {
            var primaryAfter = Cluster.ReadyPrimary(await Cluster.GetReplicasAsync(fabric, partitionId));
            return primaryAfter is not null && primaryAfter.Id != primaryBefore.Id;
        }, $"spremna primarna replika više nije {primaryBefore.Id}");
    }
}
