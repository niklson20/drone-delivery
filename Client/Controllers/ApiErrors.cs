using Contracts;
using Microsoft.AspNetCore.Mvc;

namespace Client.Controllers;

/// <summary>Odgovori sa greškom za rute sesije, narudžbi i asistenta (tech.md 3); tijelo je uvijek <see cref="ApiError"/>.</summary>
internal static class ApiErrors
{
    public static ObjectResult Unauthorized() =>
        new(new ApiError("unauthorized", "Izaberite korisnika.")) { StatusCode = StatusCodes.Status401Unauthorized };

    public static ObjectResult InvalidUser() =>
        new(new ApiError("invalid_user", "Korisnik mora biti od user0 do user10.")) { StatusCode = StatusCodes.Status400BadRequest };

    public static ObjectResult InvalidDestination() =>
        new(new ApiError("invalid_destination", "Odredište mora biti sektor mreže, sa x i y od 0 do 9, a ne sektor baze."))
            { StatusCode = StatusCodes.Status400BadRequest };

    public static ObjectResult InvalidKey() =>
        new(new ApiError("invalid_key", "Idempotency-Key mora imati od 1 do 64 znaka iz A–Z, a–z, 0–9, _ i -."))
            { StatusCode = StatusCodes.Status400BadRequest };

    public static ObjectResult InvalidTestHeader() =>
        new(new ApiError("invalid_test_header",
                "X-Fail-Step mora biti od 1 do 4, X-Reserve-Delay-Ms od 0 do 10000, a X-Departure-Delay-Slots od 0 do 10."))
            { StatusCode = StatusCodes.Status400BadRequest };

    public static ObjectResult InvalidMessage() =>
        new(new ApiError("invalid_message",
                $"Poruka mora imati od 1 do {AskRequest.MaxTextLength} znakova, a istorija najviše {AskRequest.MaxHistory} takvih poruka."))
            { StatusCode = StatusCodes.Status400BadRequest };

    public static ObjectResult NotTestMode() =>
        new(new ApiError("not_test_mode", "Ova ruta radi samo u testnom režimu.")) { StatusCode = StatusCodes.Status409Conflict };

    public static ObjectResult KeyConflict() =>
        new(new ApiError("key_conflict", "Ovaj ključ je već iskorišćen za narudžbu sa drugim odredištem."))
            { StatusCode = StatusCodes.Status409Conflict };

    public static ObjectResult NotFound() =>
        new(new ApiError("not_found", "Narudžba nije pronađena.")) { StatusCode = StatusCodes.Status404NotFound };

    public static ObjectResult TooLate() =>
        new(new ApiError("too_late", "Dron je već poletio, pa otkazivanje više nije moguće."))
            { StatusCode = StatusCodes.Status409Conflict };

    public static ObjectResult AlreadyFinished() =>
        new(new ApiError("already_finished", "Narudžba je već završena ili se zaustavlja, pa se ne može otkazati."))
            { StatusCode = StatusCodes.Status409Conflict };

    public static ObjectResult Unavailable() =>
        new(new ApiError("unavailable", "Servis trenutno nije dostupan. Pokušajte ponovo."))
            { StatusCode = StatusCodes.Status503ServiceUnavailable };
}
