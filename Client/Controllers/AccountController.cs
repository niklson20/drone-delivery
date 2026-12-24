using Contracts;
using Domain;
using Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace Client.Controllers;

/// <summary>
/// Raspoloživi iznos prijavljenog korisnika (tech.md 3). Korisnik se uzima iz kolačića, pa se tuđi račun ne može
/// pročitati. Client ne ponavlja poziv (T6): izuzetak pri pozivu servisa daje 503 <c>unavailable</c>.
/// </summary>
[ApiController]
[Route("api/account")]
public sealed class AccountController : ControllerBase
{
    private readonly Proxies _proxies;
    private readonly ILogger<AccountController> _logger;

    public AccountController(Proxies proxies, ILogger<AccountController> logger)
    {
        _proxies = proxies;
        _logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        var userId = Session.UserOf(Request);
        if (userId is null)
            return ApiErrors.Unauthorized();

        try
        {
            var availableCents = await _proxies.OrderService<IOrderService>(PartitionKeyHelper.ForAccount(userId))
                .GetAvailableCentsAsync(userId, cancellationToken);
            return Ok(new AccountResponse(availableCents));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Račun nije pročitan");
            return ApiErrors.Unavailable();
        }
    }
}
