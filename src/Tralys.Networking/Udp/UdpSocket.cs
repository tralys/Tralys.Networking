using System.Net;
using System.Net.Sockets;
using Tralys.Networking.Packets;

namespace Tralys.Networking.Udp;

// One UDP socket for both address families, or for one alone. It never waits, never fragments, and treats an error report as silence.
[FramePath]
internal sealed class UdpSocket : IUdpPort
{
    const int MostSegments = 48;
    const int RunsUntilRetry = 10_000;

    // Android and Linux may split one large buffer into packets themselves, which costs a fraction of as many calls.
    public const int LargestRun = MostSegments * ShortPacket.Datagram;

    readonly Socket socket;
    readonly SocketAddress from;
    readonly SocketAddress to;
    readonly bool isV6;
    int runsUnsplit;
    int holdsClock;

    // Unless told, both families, or IPv4 alone on a system without IPv6.
    public UdpSocket(IPEndPoint local, int bufferBytes, AddressFamily? only = null)
    {
        isV6 = only is { } one ? one == AddressFamily.InterNetworkV6 : Socket.OSSupportsIPv6;
        var family = isV6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        (from, to) = (new SocketAddress(family), new SocketAddress(family));
        socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp)
        {
            Blocking = false,
            ReceiveBufferSize = bufferBytes,
            SendBufferSize = bufferBytes,
        };
        try
        {
            if (isV6)
                socket.DualMode = only is null;
            SocketOptions.NeverFragment(socket, servesV4: !isV6 || only is null, isV6);
            SocketOptions.IgnoreErrorReports(socket);
            Segment();
            socket.Bind(new IPEndPoint(Local(local.Address), local.Port));
            Port = socket.LocalEndPoint is IPEndPoint bound ? bound.Port : 0;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        // Nothing wakes a worker for a packet: it looks every millisecond.
        holdsClock = FineClock.Hold() ? 1 : 0;
    }

    IPAddress Local(IPAddress address) =>
        isV6 ? address.MapToIPv6()
        : address.Equals(IPAddress.IPv6Any) ? IPAddress.Any
        : address.MapToIPv4();

    // Opening a socket for both families succeeds on any network. Only a connected one is refused where nothing leads, and sends nothing to find out.
    public static IPAddress? SourceTo(NetAddress to)
    {
        try
        {
            using var probe = new Socket(
                to.IsV4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6,
                SocketType.Dgram,
                ProtocolType.Udp
            );
            probe.Connect(to.ToEndPoint());
            return (probe.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    public bool CanSegment { get; private set; }

    // The smaller of the two. Linux says twice what it gives, to count its own bookkeeping.
    public int BufferBytes =>
        Math.Min(socket.ReceiveBufferSize, socket.SendBufferSize)
        / (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? 2 : 1);

    public int Port { get; }

    public bool IsDead { get; private set; }

    public bool Wait(int microseconds) =>
        !IsDead && socket.Poll(microseconds, SelectMode.SelectRead);

    public bool TryReceive(Span<byte> target, out int length, out NetAddress sender)
    {
        length = 0;
        sender = default;
        if (IsDead)
            return false;
        try
        {
            // An empty packet has nothing available and yet is there, in front of all the others.
            if (socket.Available == 0 && !Wait(0))
                return false;
            from.Size = from.Buffer.Length;
            length = socket.ReceiveFrom(target, SocketFlags.None, from);
        }
        // iOS says this for good of a socket it took away. Any other error may be a stranger's doing, and must not end the socket.
        catch (SocketException error) when (error.SocketErrorCode == SocketError.NotConnected)
        {
            IsDead = true;
            return false;
        }
        catch (SocketException)
        {
            return true;
        }
        sender = NetAddress.From(from);
        return true;
    }

    public SocketError Send(ReadOnlySpan<byte> run, NetAddress target)
    {
        var refused = SocketError.Success;
        // Nobody can be reached there, though a forged packet may claim to come from it.
        if (target.Port == 0 || !(isV6 || target.IsV4))
            return refused;
        target.CopyTo(to);
        if (run.Length > ShortPacket.Datagram)
        {
            // One route refused, and a server has many.
            if (!CanSegment && ++runsUnsplit == RunsUntilRetry)
                Segment();
            if (CanSegment && TrySend(run, ref refused))
                return refused;
        }
        while (!run.IsEmpty)
        {
            var length = Math.Min(run.Length, ShortPacket.Datagram);
            if (!TrySend(run[..length], ref refused))
                TrySend(run[..length], ref refused);
            run = run[length..];
        }
        return refused;
    }

    void Segment()
    {
        runsUnsplit = 0;
        CanSegment = SocketOptions.TrySegment(socket, ShortPacket.Datagram);
    }

    // What the system refuses to send is lost, as it would be on any full link. No address a stranger can make up may cost more than that. False once it no longer splits: the same may go through now.
    bool TrySend(ReadOnlySpan<byte> packets, ref SocketError refused)
    {
        try
        {
            socket.SendTo(packets, SocketFlags.None, to);
        }
        catch (SocketException error) when (CanSegment && !IsHarmless(error.SocketErrorCode))
        {
            // Some network cards and every IPsec tunnel refuse to split, and then even a single packet while the socket still asks for it.
            SocketOptions.TrySegment(socket, 0);
            CanSegment = false;
            return false;
        }
        catch (SocketException error)
        {
            refused = error.SocketErrorCode;
        }
        return true;
    }

    static bool IsHarmless(SocketError error) =>
        error
            is SocketError.WouldBlock
                or SocketError.NoBufferSpaceAvailable
                or SocketError.ConnectionReset
                or SocketError.ConnectionRefused
                or SocketError.HostUnreachable
                or SocketError.NetworkUnreachable
                or SocketError.NetworkDown
                or SocketError.HostDown
                or SocketError.AccessDenied
                or SocketError.AddressNotAvailable;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref holdsClock, 0) != 0)
            FineClock.LetGo();
        socket.Dispose();
    }
}
