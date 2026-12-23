using Contracts;
using Domain;
using Infrastructure;

namespace AssistantService;

/// <summary>
/// Podaci za alate iz pravih servisa (tech.md 8.2). Pravi proksi samo za interfejse za čitanje, pa ni
/// greška u kodu alata ne može promijeniti stanje. Ne ponavlja pozive (T6).
/// </summary>
internal sealed class AssistantData : IAssistantData
{
    private readonly Proxies _proxies;

    public AssistantData(Proxies proxies)
    {
        _proxies = proxies;
    }

    public Task<OrderView?> GetOrderAsync(string userId, string orderId, CancellationToken cancellationToken) =>
        _proxies.OrderService<IOrderQueries>(PartitionKeyHelper.ForAccount(userId))
            .GetOrderAsync(userId, orderId, cancellationToken);

    public Task<OrderView[]> ListOrdersAsync(string userId, CancellationToken cancellationToken) =>
        _proxies.OrderService<IOrderQueries>(PartitionKeyHelper.ForAccount(userId))
            .ListOrdersAsync(userId, cancellationToken);

    public Task<SagaView?> GetSagaAsync(string orderId, string userId, CancellationToken cancellationToken) =>
        _proxies.Orchestrator<ISagaQueries>(PartitionKeyHelper.ForOrder(orderId))
            .GetSagaAsync(orderId, userId, cancellationToken);

    public Task<Closure[]> GetClosuresAsync(string sectorId, CancellationToken cancellationToken) =>
        _proxies.Airspace<IAirspaceQueries>(PartitionKeyHelper.ForSector(sectorId))
            .GetClosuresAsync(sectorId, cancellationToken);
}
