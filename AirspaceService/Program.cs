using Microsoft.ServiceFabric.Services.Runtime;

namespace AirspaceService;

internal static class Program
{
    private static void Main()
    {
        // Ime tipa mora odgovarati ServiceTypeName iz PackageRoot/ServiceManifest.xml.
        ServiceRuntime.RegisterServiceAsync("AirspaceServiceType",
            context => new AirspaceService(context)).GetAwaiter().GetResult();

        Thread.Sleep(Timeout.Infinite);
    }
}
