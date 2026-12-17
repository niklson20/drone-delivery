using System.Fabric;
using Microsoft.ServiceFabric.Services.Runtime;

namespace AirspaceService;

/// <summary>Prazan okvir servisa. Listener i logika dolaze u kasnijim zadacima.</summary>
internal sealed class AirspaceService : StatefulService
{
    public AirspaceService(StatefulServiceContext context)
        : base(context)
    {
    }
}
