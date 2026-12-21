using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace Client.Controllers;

/// <summary>Izbor korisnika user0–user10 (tech.md 3). Sesija je kolačić <c>dd_user</c> (<see cref="Session"/>).</summary>
[ApiController]
[Route("api/session")]
public sealed class SessionController : ControllerBase
{
    /// <summary>
    /// Postavlja kolačić. Tijelo se čita ručno, da i neispravan JSON dobije <c>{ error, message }</c>:
    /// tijelo koje nije <c>{ userId }</c> sa poznatim korisnikom daje 400 <c>invalid_user</c>.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> SignIn(CancellationToken cancellationToken)
    {
        SessionRequest? body;
        try
        {
            body = await Request.ReadFromJsonAsync<SessionRequest>(cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            body = null;
        }

        if (!Session.IsKnownUser(body?.UserId))
            return ApiErrors.InvalidUser();

        Session.SignIn(Response, body!.UserId!);
        return NoContent();
    }

    [HttpGet]
    public IActionResult Current()
    {
        var userId = Session.UserOf(Request);
        return userId is null ? ApiErrors.Unauthorized() : Ok(new SessionResponse(userId));
    }
}
