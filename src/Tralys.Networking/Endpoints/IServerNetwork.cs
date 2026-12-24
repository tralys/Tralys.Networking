using System.Net;
using Tralys.Networking.Udp;

namespace Tralys.Networking.Endpoints;

internal interface IAcceptor : IDisposable
{
    IPEndPoint LocalEndPoint { get; }
}

internal interface IServerNetwork
{
    IUdpPort OpenUdp(NetServerOptions options, int worker);

    IAcceptor Listen(NetServerOptions options, Door door);
}
