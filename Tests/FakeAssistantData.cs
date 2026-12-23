using AssistantService;
using Contracts;
using Domain;

namespace Tests;

/// <summary>
/// Lažni podaci za alate asistenta (tech.md 8.2, T15). Kao pravi servisi, tuđu narudžbu i sagu vraća
/// kao nepostojeću.
/// </summary>
public sealed class FakeAssistantData : IAssistantData
{
    private readonly List<(string UserId, OrderView Order, SagaView Saga)> _orders = new();

    public List<Closure> Closures { get; } = new();

    /// <summary>Ako je postavljen, svako čitanje baca ovaj izuzetak.</summary>
    public Exception? Failure { get; set; }

    public void Add(string userId, OrderView order, SagaView saga) => _orders.Add((userId, order, saga));

    public Task<OrderView?> GetOrderAsync(string userId, string orderId, CancellationToken cancellationToken) =>
        Read(() => _orders.SingleOrDefault(o => o.UserId == userId && o.Order.OrderId == orderId).Order,
            cancellationToken)!;

    public Task<OrderView[]> ListOrdersAsync(string userId, CancellationToken cancellationToken) =>
        Read(() => _orders.Where(o => o.UserId == userId).Select(o => o.Order).ToArray(), cancellationToken);

    public Task<SagaView?> GetSagaAsync(string orderId, string userId, CancellationToken cancellationToken) =>
        Read(() => _orders.SingleOrDefault(o => o.UserId == userId && o.Order.OrderId == orderId).Saga,
            cancellationToken)!;

    public Task<Closure[]> GetClosuresAsync(string sectorId, CancellationToken cancellationToken) =>
        Read(() => Closures.Where(c => c.SectorId == sectorId).ToArray(), cancellationToken);

    private Task<T> Read<T>(Func<T> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Failure is null ? Task.FromResult(read()) : Task.FromException<T>(Failure);
    }
}
