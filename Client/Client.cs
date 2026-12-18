using System.Fabric;
using Infrastructure;
using Microsoft.ServiceFabric.Services.Communication.AspNetCore;
using Microsoft.ServiceFabric.Services.Communication.Runtime;
using Microsoft.ServiceFabric.Services.Runtime;

namespace Client;

/// <summary>
/// HTTP ulaz sistema: Kestrel na portu 8080 (endpoint <c>ServiceEndpoint</c> iz ServiceManifest-a).
/// Za sada ima samo privremene rute <c>/api/probe</c> (zadatak 1.6); pravi API (tech.md 3) dolazi u kasnijim cjelinama.
/// </summary>
internal sealed class Client : StatelessService
{
    private readonly AppSettings _settings;
    private readonly Proxies _proxies;

    public Client(StatelessServiceContext context, AppSettings settings)
        : base(context)
    {
        _settings = settings;
        _proxies = new Proxies(settings);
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
            builder.Services.AddControllers();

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
