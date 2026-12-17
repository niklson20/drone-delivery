using Microsoft.ServiceFabric.Services.Runtime;

namespace DroneService;

internal static class Program
{
    private static void Main()
    {
        // Ime tipa mora odgovarati ServiceTypeName iz PackageRoot/ServiceManifest.xml.
        ServiceRuntime.RegisterServiceAsync("DroneServiceType",
            context => new DroneService(context)).GetAwaiter().GetResult();

        Thread.Sleep(Timeout.Infinite);
    }
}
