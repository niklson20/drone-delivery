using Microsoft.ServiceFabric.Services.Runtime;

namespace DeliveryOrchestrator;

internal static class Program
{
    private static void Main()
    {
        // Ime tipa mora odgovarati ServiceTypeName iz PackageRoot/ServiceManifest.xml.
        ServiceRuntime.RegisterServiceAsync("DeliveryOrchestratorType",
            context => new DeliveryOrchestrator(context)).GetAwaiter().GetResult();

        Thread.Sleep(Timeout.Infinite);
    }
}
