using System.Fabric;
using Microsoft.ServiceFabric.Services.Runtime;

namespace Client;

/// <summary>Prazan okvir servisa. Listener i logika dolaze u kasnijim zadacima.</summary>
internal sealed class Client : StatelessService
{
    public Client(StatelessServiceContext context)
        : base(context)
    {
    }
}
