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
/// </summary>
public sealed class Proxies
{
    public static readonly Uri OrchestratorUri = new("fabric:/DroneDelivery/DeliveryOrchestrator");
    public static readonly Uri OrderServiceUri = new("fabric:/DroneDelivery/OrderService");
    public static readonly Uri DroneServiceUri = new("fabric:/DroneDelivery/DroneService");
    public static readonly Uri AirspaceServiceUri = new("fabric:/DroneDelivery/AirspaceService");

    private readonly ServiceProxyFactory _factory;

    public Proxies(AppSettings settings)
        : this(TimeSpan.FromMilliseconds(settings.CallTimeoutMs))
    {
    }

    /// <summary>Za kod van klastera, npr. <c>Tests.Integration</c>, koji nema konfiguracioni paket.</summary>
    public Proxies(TimeSpan operationTimeout)
    {
        if (operationTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(operationTimeout), "Rok poziva mora biti pozitivan.");

        OperationTimeout = operationTimeout;
        _factory = new ServiceProxyFactory(handler => new FabricTransportServiceRemotingClientFactory(
            new FabricTransportRemotingSettings { OperationTimeout = operationTimeout },
            handler));
    }

    public TimeSpan OperationTimeout { get; }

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
