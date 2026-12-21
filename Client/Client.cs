using System.Fabric;
using System.Text.Json.Serialization;
using Domain;
using Infrastructure;
using Microsoft.ServiceFabric.Services.Communication.AspNetCore;
using Microsoft.ServiceFabric.Services.Communication.Runtime;
using Microsoft.ServiceFabric.Services.Runtime;

namespace Client;

/// <summary>
/// HTTP ulaz sistema: Kestrel na portu 8080 (endpoint <c>ServiceEndpoint</c> iz ServiceManifest-a).
/// Rute iz tech.md 3 su u <c>Controllers</c>, a forma u <c>Views/Home/Index.cshtml</c>.
/// </summary>
internal sealed class Client : StatelessService
{
    private readonly AppSettings _settings;
    private readonly Proxies _proxies;
    private readonly ISlotClock _clock;
    private readonly SnapshotCollector _snapshots;

    public Client(StatelessServiceContext context, AppSettings settings)
        : base(context)
    {
        _settings = settings;
        _proxies = new Proxies(settings);
        _clock = new SystemSlotClock(settings.SlotSeconds, settings.TakeoffWindowPercent);
        _snapshots = new SnapshotCollector(_proxies, _clock);
    }

    protected override IEnumerable<ServiceInstanceListener> CreateServiceInstanceListeners() => new[]
    {
        new ServiceInstanceListener(ctx => new KestrelCommunicationListener(ctx, "ServiceEndpoint", (url, listener) =>
        {
            var builder = WebApplication.CreateBuilder();

            Logging.Configure(builder.Logging);

            builder.Services.AddSingleton(ctx);
            builder.Services.AddSingleton(_settings);
            builder.Services.AddSingleton(_proxies);
            builder.Services.AddSingleton(_clock);
            builder.Services.AddSingleton(_snapshots);
            // Enumi se pišu imenom, npr. "status": "InFlight" (tech.md 3). Stranica / je Razor view (HomeController).
            builder.Services.AddControllersWithViews()
                .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

            // Bez sufiksa u adresi: jedna instanca na portu 8080, a skripte koriste http://localhost:8080/api.
            builder.WebHost
                .UseKestrel()
                .UseContentRoot(Directory.GetCurrentDirectory())
                .UseServiceFabricIntegration(listener, ServiceFabricIntegrationOptions.None)
                .UseUrls(url);

            var app = builder.Build();
            app.MapControllers();
            return app;
        }))
    };
}
