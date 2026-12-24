using System.Net;
using System.Net.Sockets;

namespace Tralys.Networking.Tests.Endpoints;

// This machine at both of its addresses, whatever its own `localhost` leads to.
static class BothFamilies
{
    // Below what a system hands out by itself, or somebody else could take a port while nobody listens there.
    const int FirstPort = 20_000;
    const int Ports = 10_000;

    static readonly IPAddress[] addresses = [IPAddress.IPv6Loopback, IPAddress.Loopback];
    static int last = Environment.ProcessId;

    public static Task<IPAddress[]> Find(string host, CancellationToken stop) =>
        Task.FromResult(IPAddress.TryParse(host, out var address) ? [address] : addresses);

    public static int FreePort()
    {
        while (true)
        {
            var port = FirstPort + (int)((uint)Interlocked.Increment(ref last) % Ports);
            if (addresses.All(address => IsFree(new IPEndPoint(address, port))))
                return port;
        }
    }

    static bool IsFree(IPEndPoint at)
    {
        using var tcp = new Socket(at.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        using var udp = new Socket(at.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            tcp.Bind(at);
            udp.Bind(at);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
