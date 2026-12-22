using System.Fabric;
using Domain;
using Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.ServiceFabric.Services.Runtime;

namespace AirspaceService;

internal static class Program
{
    private static void Main()
    {
        using var loggerFactory = Logging.CreateFactory();
        var logger = loggerFactory.CreateLogger("AirspaceService");

        // Neispravna konfiguracija baca izuzetak, pa se servis ne registruje (tech.md 2.1).
        var settings = AppSettings.Load(FabricRuntime.GetActivationContext(), logger);
        var clock = new SystemSlotClock(settings.SlotSeconds, settings.TakeoffWindowPercent);
        var proxies = new Proxies(settings);

        // Ime tipa mora odgovarati ServiceTypeName iz PackageRoot/ServiceManifest.xml.
        ServiceRuntime.RegisterServiceAsync("AirspaceServiceType",
            context => new AirspaceService(context, settings, clock, proxies, logger)).GetAwaiter().GetResult();

        Thread.Sleep(Timeout.Infinite);
    }
}
