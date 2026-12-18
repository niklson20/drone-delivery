using System.Fabric;
using Contracts;
using Microsoft.ServiceFabric.Data.Collections;
using Microsoft.ServiceFabric.Services.Communication.Runtime;
using Microsoft.ServiceFabric.Services.Remoting.V2.FabricTransport.Runtime;
using Microsoft.ServiceFabric.Services.Runtime;

namespace AirspaceService;

/// <summary>
/// Za sada samo privremena proba (<see cref="IProbeService"/>, zadatak 1.5).
/// Pravi interfejs i kolekcije dolaze u cjelini 3.
/// </summary>
internal sealed class AirspaceService : StatefulService, IProbeService
{
    private const string ProbeDictionary = "probe";

    // Čekanje na zaključan red traje najviše 2 s (tech.md 4).
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    public AirspaceService(StatefulServiceContext context)
        : base(context)
    {
    }

    // Bez listenOnSecondary: čita se samo sa primarne replike (tech.md 4, db.md 1).
    protected override IEnumerable<ServiceReplicaListener> CreateServiceReplicaListeners() => new[]
    {
        new ServiceReplicaListener(ctx => new FabricTransportServiceRemotingListener(ctx, this))
    };

    public async Task PutAsync(string name, string value, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(value);

        var probe = await StateManager.GetOrAddAsync<IReliableDictionary<string, string>>(ProbeDictionary);
        using var tx = StateManager.CreateTransaction();
        await probe.SetAsync(tx, name, value, LockTimeout, cancellationToken);
        await tx.CommitAsync();
    }

    public async Task<string?> GetAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        var probe = await StateManager.GetOrAddAsync<IReliableDictionary<string, string>>(ProbeDictionary);
        using var tx = StateManager.CreateTransaction();
        var value = await probe.TryGetValueAsync(tx, name, LockTimeout, cancellationToken);
        return value.HasValue ? value.Value : null;
    }
}
