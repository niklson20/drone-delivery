using Microsoft.ServiceFabric.Services.Runtime;

namespace OrderService;

internal static class Program
{
    private static void Main()
    {
        // Ime tipa mora odgovarati ServiceTypeName iz PackageRoot/ServiceManifest.xml.
        ServiceRuntime.RegisterServiceAsync("OrderServiceType",
            context => new OrderService(context)).GetAwaiter().GetResult();

        Thread.Sleep(Timeout.Infinite);
    }
}
