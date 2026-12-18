using System.Runtime.Serialization;
using Contracts;
using Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace Client.Controllers;

/// <summary>
/// Privremene rute za probu AirspaceService-a (zadatak 1.6). Ključ particije bira pozivalac.
/// Uklanjaju se u cjelini 3, zajedno sa <see cref="IProbeService"/>.
/// Tijela i greške imaju oblik iz tech.md 3: <c>{ value }</c> i <c>{ error, message }</c>.
/// </summary>
[ApiController]
[Route("api/probe/{partitionKey:long}/{name}")]
public sealed class ProbeController : ControllerBase
{
    private readonly Proxies _proxies;
    private readonly ILogger<ProbeController> _logger;

    public ProbeController(Proxies proxies, ILogger<ProbeController> logger)
    {
        _proxies = proxies;
        _logger = logger;
    }

    [HttpPut]
    public async Task<IActionResult> PutAsync(long partitionKey, string name, [FromBody] ProbeValue body,
        CancellationToken cancellationToken)
    {
        if (body.Value is null)
            return BadRequest(new ErrorBody("invalid_value", "Nedostaje vrijednost."));

        try
        {
            // Client ne ponavlja poziv (T6).
            await _proxies.Airspace<IProbeService>(partitionKey).PutAsync(name, body.Value, cancellationToken);
            return NoContent();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Proba: upis nije uspio, particija {PartitionKey}", partitionKey);
            return Unavailable();
        }
    }

    [HttpGet]
    public async Task<IActionResult> GetAsync(long partitionKey, string name, CancellationToken cancellationToken)
    {
        string? value;
        try
        {
            value = await _proxies.Airspace<IProbeService>(partitionKey).GetAsync(name, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Proba: čitanje nije uspjelo, particija {PartitionKey}", partitionKey);
            return Unavailable();
        }

        return value is null
            ? NotFound(new ErrorBody("not_found", "Vrijednost ne postoji u toj particiji."))
            : Ok(new ProbeValue { Value = value });
    }

    private ObjectResult Unavailable() =>
        StatusCode(StatusCodes.Status503ServiceUnavailable,
            new ErrorBody("unavailable", "Servis trenutno nije dostupan. Pokušajte ponovo."));

    [DataContract]
    public sealed record ProbeValue
    {
        [DataMember] public string? Value { get; init; }
    }

    [DataContract]
    public sealed record ErrorBody(
        [property: DataMember] string Error,
        [property: DataMember] string Message);
}
