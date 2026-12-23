using System.Globalization;
using Domain;
using Microsoft.AspNetCore.Mvc;

namespace Client.Controllers;

/// <summary>
/// Stranica <c>/</c> (tech.md 3): forma sa izborom korisnika i odredištem, lista narudžbi izabranog korisnika i chat.
/// Forma šalje zahtjeve JavaScript-om na rute iz <see cref="SessionController"/>,
/// <see cref="OrdersController"/> i <see cref="AssistantController"/>.
/// </summary>
public sealed class HomeController : Controller
{
    /// <summary>Idempotency-Key pravi server, jednom, kada pravi stranicu, i upisuje ga u skriveno polje.</summary>
    [HttpGet("/")]
    public IActionResult Index() => View(new HomePage
    {
        UserId = Session.UserOf(Request),
        UserIds = World.UserIds.ToArray(),
        IdempotencyKey = Guid.NewGuid().ToString("D", CultureInfo.InvariantCulture),
    });
}

/// <summary>Model stranice <c>/</c>.</summary>
public sealed record HomePage
{
    /// <summary>Prijavljeni korisnik, ili null bez sesije.</summary>
    public string? UserId { get; init; }

    public required string[] UserIds { get; init; }

    public required string IdempotencyKey { get; init; }
}
