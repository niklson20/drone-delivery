using System.Diagnostics;
using System.Fabric;
using System.Fabric.Query;
using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Povezivanje sa lokalnim klasterom i čekanje poslije pada replike (tech.md 11.2).
/// Aplikaciju instalira <c>deploy.ps1</c>, a ne testovi.
/// </summary>
internal static class Cluster
{
    public const string Endpoint = "localhost:19000";

    /// <summary>Najduže čekanje da particija ponovo postane dostupna (tech.md 11.2).</summary>
    public static readonly TimeSpan RecoveryTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Rok jednog poziva servisa, kao podrazumijevani <c>CallTimeoutMs</c> (tech.md 9).</summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromMilliseconds(2000);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    public static FabricClient Connect() => new(Endpoint);

    /// <summary>
    /// T sa kojim se aplikacija instalira za integracione testove: <c>deploy.ps1 -SlotSeconds 5 -TestMode</c>
    /// (cjelina 3, „Kako se provjerava").
    /// </summary>
    public const int SlotSeconds = 5;

    /// <summary>
    /// Sat sa istim T kao instalirana aplikacija. Testovi koriste samo tekući slot, pa prozor za
    /// polijetanje nije bitan i uzima se podrazumijevana vrijednost iz tech.md 9.
    /// </summary>
    public static ISlotClock SlotClock() => new SystemSlotClock(SlotSeconds, takeoffWindowPercent: 25);

    /// <summary>
    /// Sektori koje koriste samo testovi zatvaranja (cjelina 3, „Kako se provjerava"): prvi i
    /// posljednji red mreže.
    /// </summary>
    public static readonly string[] ClosureSectors = World.AllSectors
        .Where(s => s.Y is 0 or World.GridSize - 1)
        .Select(s => s.Id)
        .ToArray();

    /// <summary>
    /// Ponavlja poziv dok ne uspije, najviše <see cref="RecoveryTimeout"/>. Svaki pokušaj ograničava
    /// <c>OperationTimeout</c> proksija. Poslije roka se baca greška posljednjeg pokušaja.
    /// </summary>
    public static async Task<T> RetryAsync<T>(Func<Task<T>> call)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return await call();
            }
            catch (Exception) when (elapsed.Elapsed < RecoveryTimeout)
            {
                await Task.Delay(PollInterval);
            }
        }
    }

    public static Task RetryAsync(Func<Task> call) =>
        RetryAsync(async () =>
        {
            await call();
            return true;
        });

    /// <summary>
    /// Čeka da uslov bude ispunjen, najviše <paramref name="timeout"/>, a bez njega <see cref="RecoveryTimeout"/>.
    /// Greška pri upitu znači da uslov još nije ispunjen. Poslije roka test pada sa opisom uslova.
    /// </summary>
    public static async Task WaitUntilAsync(Func<Task<bool>> condition, string description, TimeSpan? timeout = null)
    {
        var limit = timeout ?? RecoveryTimeout;
        var elapsed = Stopwatch.StartNew();
        Exception? lastError = null;
        while (elapsed.Elapsed < limit)
        {
            try
            {
                if (await condition())
                    return;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }

            await Task.Delay(PollInterval);
        }

        throw new TimeoutException(
            $"Za {limit.TotalSeconds:0} s nije ispunjeno: {description}.", lastError);
    }

    /// <summary>Id Int64 particije servisa koja sadrži ključ.</summary>
    public static async Task<Guid> GetPartitionIdAsync(FabricClient fabric, Uri serviceName, long partitionKey)
    {
        var partitions = await fabric.QueryManager.GetPartitionListAsync(serviceName);
        return partitions
            .Select(p => p.PartitionInformation)
            .OfType<Int64RangePartitionInformation>()
            .Single(info => info.LowKey <= partitionKey && partitionKey <= info.HighKey)
            .Id;
    }

    /// <summary>Opsezi svih Int64 particija servisa.</summary>
    public static async Task<Int64RangePartitionInformation[]> GetInt64PartitionsAsync(FabricClient fabric, Uri serviceName)
    {
        var partitions = await fabric.QueryManager.GetPartitionListAsync(serviceName);
        return partitions
            .Select(p => p.PartitionInformation)
            .OfType<Int64RangePartitionInformation>()
            .ToArray();
    }

    /// <summary>
    /// Pauzira ili nastavlja slanje iz <c>stormOutbox</c> na svim particijama AirspaceService-a (tech.md 9).
    /// Bez pauze petlja briše obavještenje čim ga orkestrator potvrdi, pa ga test ne bi našao u snimku.
    /// </summary>
    public static async Task SetStormOutboxPausedAsync(Proxies proxies, bool paused)
    {
        using var fabric = Connect();
        var partitions = await GetInt64PartitionsAsync(fabric, Proxies.AirspaceServiceUri);
        var results = await Task.WhenAll(partitions.Select(p => RetryAsync(() =>
            proxies.Airspace<IAirspaceService>(p.LowKey).SetStormOutboxPausedAsync(paused, CancellationToken.None))));
        Assert.All(results, r => Assert.Equal(SetStormOutboxPausedOutcome.Ok, r.Outcome));
    }

    /// <summary>Korisnik testa, <c>test-{guid}</c>, koji nijedan drugi test ne koristi (cjelina 3, „Kako se provjerava").</summary>
    public static string NewTestUserId() => "test-" + Guid.NewGuid().ToString("N");

    /// <summary>Replike stateful particije, sa ulogom i stanjem.</summary>
    public static async Task<StatefulServiceReplica[]> GetReplicasAsync(FabricClient fabric, Guid partitionId)
    {
        var replicas = await fabric.QueryManager.GetReplicaListAsync(partitionId);
        return replicas.OfType<StatefulServiceReplica>().ToArray();
    }

    /// <summary>Spremna primarna replika, ili null ako je particija trenutno nema.</summary>
    public static StatefulServiceReplica? ReadyPrimary(IEnumerable<StatefulServiceReplica> replicas) =>
        replicas.SingleOrDefault(r => r.ReplicaRole == ReplicaRole.Primary && r.ReplicaStatus == ServiceReplicaStatus.Ready);

    /// <summary>Particija ima spremnu primarnu i sve sekundarne replike, pa se smije oboriti.</summary>
    public static bool IsStable(IReadOnlyCollection<StatefulServiceReplica> replicas, int targetReplicaSetSize) =>
        replicas.Count == targetReplicaSetSize
        && ReadyPrimary(replicas) is not null
        && replicas.All(r => r.ReplicaStatus == ServiceReplicaStatus.Ready
                             && r.ReplicaRole is ReplicaRole.Primary or ReplicaRole.ActiveSecondary);
}
