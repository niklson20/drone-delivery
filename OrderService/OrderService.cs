using System.Fabric;
using Microsoft.ServiceFabric.Services.Runtime;

namespace OrderService;

/// <summary>Prazan okvir servisa. Listener i logika dolaze u kasnijim zadacima.</summary>
internal sealed class OrderService : StatefulService
{
    public OrderService(StatefulServiceContext context)
        : base(context)
    {
    }
}
