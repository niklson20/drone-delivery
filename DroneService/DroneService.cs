using System.Fabric;
using Microsoft.ServiceFabric.Services.Runtime;

namespace DroneService;

/// <summary>Prazan okvir servisa. Listener i logika dolaze u kasnijim zadacima.</summary>
internal sealed class DroneService : StatefulService
{
    public DroneService(StatefulServiceContext context)
        : base(context)
    {
    }
}
