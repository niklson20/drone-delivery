using Microsoft.ServiceFabric.Services.Runtime;

namespace Client;

internal static class Program
{
    private static void Main()
    {
        // Ime tipa mora odgovarati ServiceTypeName iz PackageRoot/ServiceManifest.xml.
        ServiceRuntime.RegisterServiceAsync("ClientType",
            context => new Client(context)).GetAwaiter().GetResult();

        Thread.Sleep(Timeout.Infinite);
    }
}
