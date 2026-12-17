using Microsoft.ServiceFabric.Services.Runtime;

namespace AssistantService;

internal static class Program
{
    private static void Main()
    {
        // Ime tipa mora odgovarati ServiceTypeName iz PackageRoot/ServiceManifest.xml.
        ServiceRuntime.RegisterServiceAsync("AssistantServiceType",
            context => new AssistantService(context)).GetAwaiter().GetResult();

        Thread.Sleep(Timeout.Infinite);
    }
}
