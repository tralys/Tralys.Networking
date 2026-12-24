using System.Net;
using System.Net.Sockets;

namespace Tralys.Networking.Tests.Endpoints;

// A listener whose queue is full answers nobody.
sealed class SwallowingAddress : IDisposable
{
    readonly Socket listener = NewSocket();
    readonly List<Socket> waiting = [];

    public SwallowingAddress(int port)
    {
        var at = new IPEndPoint(IPAddress.IPv6Loopback, port);
        listener.Bind(at);
        listener.Listen(0);
        while (IsTaken(at)) { }
    }

    static Socket NewSocket() =>
        new(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);

    bool IsTaken(IPEndPoint at)
    {
        var one = NewSocket();
        waiting.Add(one);
        one.Blocking = false;
        try
        {
            one.Connect(at);
        }
        catch (SocketException begun) when (begun.SocketErrorCode == SocketError.WouldBlock) { }
        return one.Poll(200_000, SelectMode.SelectWrite);
    }

    public void Dispose()
    {
        waiting.ForEach(one => one.Dispose());
        listener.Dispose();
    }
}
