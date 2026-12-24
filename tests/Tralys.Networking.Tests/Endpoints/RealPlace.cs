using System.Diagnostics;
using System.Net;

namespace Tralys.Networking.Tests.Endpoints;

sealed class RealPlace(Func<NetServerOptions, NetServerOptions>? change = null)
    : Place<Guest>(Changed(change))
{
    public static readonly TimeSpan Blink = TimeSpan.FromMilliseconds(1);

    readonly long started = Stopwatch.GetTimestamp();

    static NetServerOptions Changed(Func<NetServerOptions, NetServerOptions>? change)
    {
        var options = new NetServerOptions
        {
            Listen = new IPEndPoint(IPAddress.IPv6Any, 0),
            UdpPorts = [0],
            SocketBuffer = 1 << 18,
            MaxConnections = 1_000,
        };
        return change?.Invoke(options) ?? options;
    }

    public override TimeSpan Now => Stopwatch.GetElapsedTime(started);

    protected override TimeSpan Patience => TimeSpan.FromSeconds(10);

    public NetEndpoint At => new("localhost", Server.LocalEndPoint.Port);

    public Guest Connect(
        Func<NetClientOptions, NetClientOptions>? change = null,
        NetEndpoint? at = null
    )
    {
        var options = new NetClientOptions { BuildId = "test", Lookup = BothFamilies.Find };
        var client = new NetClient(change?.Invoke(options) ?? options);
        Clients.Add(new Guest(client, [], client.Connect(at ?? At, "hi"u8)));
        return Clients[^1];
    }

    public override void Step()
    {
        if (!Turn())
            Server.ParkWorker(0, Blink);
    }
}
