using System.Net;
using Tralys.Networking.Links;
using Tralys.Networking.Udp;

namespace Tralys.Networking.Endpoints;

internal interface IClientNetwork
{
    Task<Dialled> Dial(NetEndpoint server, NetClientOptions options, CancellationToken stop);

    // Throws for one that no dial can reach.
    void Check(NetEndpoint server) => server.Validate();

    // For a log line.
    string NameOf(NetEndpoint server) => $"{server.Host}:{server.Port}";

    // The device's own address on the way there, or null when it has no way.
    IPAddress? SourceTo(NetAddress to);

    // Null when none can be opened there. An exception would end the session.
    IUdpPort? OpenUdp(IPAddress source, int bufferBytes);
}
