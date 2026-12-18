using Microsoft.Extensions.Logging;

namespace Infrastructure;

/// <summary>
/// Logovi su JSON linije na konzoli, sa vremenom u UTC-u (tech.md 10, T13). Service Fabric ih preko
/// <c>ConsoleRedirection</c> iz ServiceManifest-a upisuje u datoteke čvora. Slova van ASCII-ja se
/// pišu kao \u010D, jer konzola procesa koristi kodnu stranu sistema; ConvertFrom-Json ih vraća u č.
/// </summary>
public static class Logging
{
    /// <summary>Podešava builder; koristi ga i Client, kada dobije ASP.NET Core host.</summary>
    public static void Configure(ILoggingBuilder builder)
    {
        builder.ClearProviders();
        builder.SetMinimumLevel(LogLevel.Information);
        // ASP.NET Core bilježi svaki HTTP zahtjev u više redova; od Warning-a, da ne potiskuje logove servisa (tech.md 10).
        builder.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.AddJsonConsole(options =>
        {
            options.UseUtcTimestamp = true;
            options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
            options.IncludeScopes = true;
        });
    }

    public static ILoggerFactory CreateFactory() => LoggerFactory.Create(Configure);
}
