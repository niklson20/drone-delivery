using System.Collections.Concurrent;
using System.Fabric;
using Microsoft.ServiceFabric.Services.Client;
using Microsoft.ServiceFabric.Services.Remoting;
using Microsoft.ServiceFabric.Services.Remoting.Client;
using Microsoft.ServiceFabric.Services.Remoting.FabricTransport;
using Microsoft.ServiceFabric.Services.Remoting.V2.FabricTransport.Client;

namespace Infrastructure;

/// <summary>
/// Jedino mjesto na kojem se prave proksi za pozive između servisa (tech.md 4). Svi proksi dijele
/// jednu fabriku, pa za svaki poziv važi <c>OperationTimeout</c> iz <c>CallTimeoutMs</c>.
/// Ključ particije računa pozivalac preko <c>Domain.PartitionKeyHelper</c>, a ime zone preko <c>Domain.Zones</c>.
/// Za upite nad svim particijama daje i LowKey svih Int64 particija servisa.
/// </summary>
public sealed class Proxies
{
    public static readonly Uri OrchestratorUri = new("fabric:/DroneDelivery/DeliveryOrchestrator");
    public static readonly Uri OrderServiceUri = new("fabric:/DroneDelivery/OrderService");
    public static readonly Uri DroneServiceUri = new("fabric:/DroneDelivery/DroneService");
    public static readonly Uri AirspaceServiceUri = new("fabric:/DroneDelivery/AirspaceService");

    private readonly ServiceProxyFactory _factory;

    // FabricClient je skup za pravljenje, pa se pravi jednom, tek kada zatreba lista particija (Vježba 1).
    private readonly Lazy<FabricClient> _fabricClient;

    // LowKey svih Int64 particija, po servisu. Broj particija se ne mijenja, pa se lista čita jednom (tech.md 2.1).
    private readonly ConcurrentDictionary<Uri, long[]> _partitionLowKeys = new();

    public Proxies(AppSettings settings)
        : this(TimeSpan.FromMilliseconds(settings.CallTimeoutMs))
    {
    }

    /// <summary>
    /// Za kod van klastera, npr. <c>Tests.Integration</c>, koji nema konfiguracioni paket.
    /// <paramref name="clusterEndpoint"/> je adresa klastera za upit o particijama, npr. <c>localhost:19000</c>;
    /// bez nje se <c>FabricClient</c> povezuje sa lokalnim klasterom, kao u servisu.
    /// </summary>
    public Proxies(TimeSpan operationTimeout, string? clusterEndpoint = null)
    {
        if (operationTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(operationTimeout), "Rok poziva mora biti pozitivan.");

        OperationTimeout = operationTimeout;
        _factory = new ServiceProxyFactory(handler => new FabricTransportServiceRemotingClientFactory(
            new FabricTransportRemotingSettings { OperationTimeout = operationTimeout },
            handler));
        _fabricClient = new Lazy<FabricClient>(() =>
            clusterEndpoint is null ? new FabricClient() : new FabricClient(clusterEndpoint));
    }

    public TimeSpan OperationTimeout { get; }

    /// <summary>
    /// LowKey svih Int64 particija servisa, rastuće, za upite nad svim particijama (snimci, metrike).
    /// Svaki LowKey pripada svojoj particiji, pa se koristi kao ključ proksija.
    /// </summary>
    public async Task<long[]> Int64PartitionKeysAsync(Uri serviceName)
    {
        if (_partitionLowKeys.TryGetValue(serviceName, out var cached))
            return cached;

        var partitions = await _fabricClient.Value.QueryManager.GetPartitionListAsync(serviceName);
        var lowKeys = partitions
            .Select(p => ((Int64RangePartitionInformation)p.PartitionInformation).LowKey)
            .Order()
            .ToArray();
        if (lowKeys.Length == 0)
            throw new InvalidOperationException($"Servis {serviceName} nema particija.");

        return _partitionLowKeys.GetOrAdd(serviceName, lowKeys);
    }

    /// <summary>DeliveryOrchestrator, Int64 particija; ključ je hash(orderId).</summary>
    public T Orchestrator<T>(long partitionKey) where T : IService =>
        _factory.CreateServiceProxy<T>(OrchestratorUri, new ServicePartitionKey(partitionKey));

    /// <summary>OrderService, Int64 particija; ključ je hash(userId).</summary>
    public T OrderService<T>(long partitionKey) where T : IService =>
        _factory.CreateServiceProxy<T>(OrderServiceUri, new ServicePartitionKey(partitionKey));

    /// <summary>AirspaceService, Int64 particija; ključ je hash(sectorId).</summary>
    public T Airspace<T>(long partitionKey) where T : IService =>
        _factory.CreateServiceProxy<T>(AirspaceServiceUri, new ServicePartitionKey(partitionKey));

    /// <summary>DroneService, imenovana particija <c>zone-0</c> do <c>zone-3</c>.</summary>
    public T DroneZone<T>(string partitionName) where T : IService
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partitionName);
        return _factory.CreateServiceProxy<T>(DroneServiceUri, new ServicePartitionKey(partitionName));
    }
}
