using System.Fabric;
using System.Net.Http.Headers;
using Contracts;
using Domain;
using Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.ServiceFabric.Services.Communication.Runtime;
using Microsoft.ServiceFabric.Services.Remoting.V2.FabricTransport.Runtime;
using Microsoft.ServiceFabric.Services.Runtime;

namespace AssistantService;

/// <summary>
/// AI asistent (tech.md 8): povezuje petlju, alate i LLM. Ne čuva ništa između poruka, a istoriju šalje
/// pregledač (T4), pa svaku poruku može obraditi bilo koja instanca.
/// </summary>
internal sealed class AssistantService : StatelessService, IAssistantService
{
    private readonly AssistantLoop _loop;

    public AssistantService(StatelessServiceContext context, AppSettings settings, ISlotClock clock, Proxies proxies,
        ILogger logger)
        : base(context)
    {
        // Jedan HttpClient za cijeli život servisa; rokove postavlja petlja.
        var http = new HttpClient { BaseAddress = settings.LlmBaseUrl };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.LlmApiKey);

        var options = new AssistantOptions
        {
            Model = settings.LlmModel,
            MaxCalls = settings.AssistantMaxCalls,
            Deadline = TimeSpan.FromSeconds(settings.AssistantDeadlineSeconds),
        };
        _loop = new AssistantLoop(http, options, SystemPrompt.Text, AssistantTools.All,
            new ToolExecutor(new AssistantData(proxies), clock, logger), logger);
    }

    protected override IEnumerable<ServiceInstanceListener> CreateServiceInstanceListeners() => new[]
    {
        new ServiceInstanceListener(ctx => new FabricTransportServiceRemotingListener(ctx, this))
    };

    public Task<AskResult> AskAsync(AskRequest request, CancellationToken cancellationToken) =>
        _loop.RunAsync(request, cancellationToken);
}
