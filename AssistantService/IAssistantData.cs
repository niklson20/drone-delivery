using Contracts;
using Domain;

namespace AssistantService;

/// <summary>
/// Podaci koje alati čitaju (tech.md 8.2). Nema metodu koja mijenja stanje, pa ga ni greška u alatu
/// ne može promijeniti. Servis ga implementira proksijima za čitanje, a testovi lažnim podacima (T15).
/// </summary>
public interface IAssistantData
{
    /// <summary>Narudžba korisnika, ili null za tuđu i nepostojeću.</summary>
    Task<OrderView?> GetOrderAsync(string userId, string orderId, CancellationToken cancellationToken);

    /// <summary>Sve narudžbe korisnika, od najnovije.</summary>
    Task<OrderView[]> ListOrdersAsync(string userId, CancellationToken cancellationToken);

    /// <summary>Saga korisnika, ili null za tuđu i nepostojeću.</summary>
    Task<SagaView?> GetSagaAsync(string orderId, string userId, CancellationToken cancellationToken);

    /// <summary>Zatvaranja sektora, od najnovijeg.</summary>
    Task<Closure[]> GetClosuresAsync(string sectorId, CancellationToken cancellationToken);
}
