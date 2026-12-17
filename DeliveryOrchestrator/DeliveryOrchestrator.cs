using System.Fabric;
using Microsoft.ServiceFabric.Services.Runtime;

namespace DeliveryOrchestrator;

/// <summary>Prazan okvir servisa. Listener i logika dolaze u kasnijim zadacima.</summary>
internal sealed class DeliveryOrchestrator : StatefulService
{
    public DeliveryOrchestrator(StatefulServiceContext context)
        : base(context)
    {
    }
}
