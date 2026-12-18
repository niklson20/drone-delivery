using System.Fabric;
using Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.ServiceFabric.Services.Runtime;

namespace Client;

internal static class Program
{
    private static void Main()
    {
        using var loggerFactory = Logging.CreateFactory();
        var logger = loggerFactory.CreateLogger("Client");

        // Neispravna konfiguracija baca izuzetak, pa se servis ne registruje (tech.md 2.1).
        var settings = AppSettings.Load(FabricRuntime.GetActivationContext(), logger);

        // Ime tipa mora odgovarati ServiceTypeName iz PackageRoot/ServiceManifest.xml.
        ServiceRuntime.RegisterServiceAsync("ClientType",
            context => new Client(context, settings)).GetAwaiter().GetResult();

        Thread.Sleep(Timeout.Infinite);
    }
}
