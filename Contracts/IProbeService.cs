using Microsoft.ServiceFabric.Services.Remoting;

namespace Contracts;

/// <summary>
/// Privremena proba AirspaceService-a (zadatak 1.5): upis i čitanje iz Reliable Dictionary-ja <c>probe</c>.
/// Ključ particije bira pozivalac. Uklanja se u cjelini 3, kada AirspaceService dobije pravi interfejs.
/// </summary>
public interface IProbeService : IService
{
    /// <summary>Upisuje vrijednost pod imenom; ponovljen upis iste vrijednosti ostavlja isto stanje.</summary>
    Task PutAsync(string name, string value, CancellationToken cancellationToken);

    /// <summary>Vraća upisanu vrijednost, ili null ako je u toj particiji nema.</summary>
    Task<string?> GetAsync(string name, CancellationToken cancellationToken);
}
