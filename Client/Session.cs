using Domain;

namespace Client;

/// <summary>
/// Sesija je kolačić <c>dd_user</c> sa userId-jem, bez potpisa, jer specifikacija ne traži lozinku
/// (tech.md 3). Korisnik se uvijek uzima iz kolačića, nikad iz tijela zahtjeva.
/// </summary>
internal static class Session
{
    public const string CookieName = "dd_user";

    /// <summary>Da li je userId jedan od korisnika user0–user10 (<see cref="World.UserIds"/>).</summary>
    public static bool IsKnownUser(string? userId) =>
        userId is not null && World.UserIds.Contains(userId);

    /// <summary>Prijavljeni korisnik, ili null bez kolačića ili sa nepoznatim korisnikom.</summary>
    public static string? UserOf(HttpRequest request) =>
        request.Cookies.TryGetValue(CookieName, out var userId) && IsKnownUser(userId) ? userId : null;

    public static void SignIn(HttpResponse response, string userId) =>
        response.Cookies.Append(CookieName, userId, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
        });
}
