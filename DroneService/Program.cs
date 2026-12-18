using System.Fabric;
using Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.ServiceFabric.Services.Runtime;

namespace DroneService;

internal static class Program
{
    private static void Main()
    {
        using var loggerFactory = Logging.CreateFactory();
        var logger = loggerFactory.CreateLogger("DroneService");

        // Neispravna konfiguracija baca izuzetak, pa se servis ne registruje (tech.md 2.1).
        // Servisi dobijaju podešavanja u konstruktoru kada ih budu koristili.
        AppSettings.Load(FabricRuntime.GetActivationContext(), logger);

        // Ime tipa mora odgovarati ServiceTypeName iz PackageRoot/ServiceManifest.xml.
        ServiceRuntime.RegisterServiceAsync("DroneServiceType",
            context => new DroneService(context, logger)).GetAwaiter().GetResult();

        Thread.Sleep(Timeout.Infinite);
    }
}
