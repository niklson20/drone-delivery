using System.Fabric;
using Microsoft.ServiceFabric.Services.Runtime;

namespace AssistantService;

/// <summary>Prazan okvir servisa. Listener i logika dolaze u kasnijim zadacima.</summary>
internal sealed class AssistantService : StatelessService
{
    public AssistantService(StatelessServiceContext context)
        : base(context)
    {
    }
}
