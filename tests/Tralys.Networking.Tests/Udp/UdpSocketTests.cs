using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Tralys.Networking.Boundary;
using Tralys.Networking.Packets;
using Tralys.Networking.Udp;
using TUnit.Assertions.Enums;

namespace Tralys.Networking.Tests.Udp;

[ParallelGroup(RealTime.Group)]
public class UdpSocketTests
{
    const int BufferBytes = 8 << 20;

    static UdpSocket Open(string address = "::") =>
        new(new IPEndPoint(IPAddress.Parse(address), 0), BufferBytes);

    static int Read(Socket socket, int level, int option)
    {
        Span<byte> value = stackalloc byte[4];
        socket.GetRawSocketOption(level, option, value);
        return BitConverter.ToInt32(value);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "socket")]
    static extern ref Socket SocketOf(UdpSocket udp);

    static List<(int Length, NetAddress From)> ReceiveAll(UdpSocket socket, int count)
    {
        var buffer = new byte[2_048];
        var received = new List<(int, NetAddress)>();
        while (received.Count < count && socket.Wait(1_000_000))
        while (socket.TryReceive(buffer, out var length, out var from))
            received.Add((length, from));
        return received;
    }

    [Test]
    [DisplayName("M7: one socket serves $address, and an IPv4 peer shows as plain IPv4")]
    [Arguments("127.0.0.1")]
    [Arguments("::1")]
    public async Task BothFamilies(string address)
    {
        using var server = Open();
        using var client = Open();
        var target = NetAddress.From(new IPEndPoint(IPAddress.Parse(address), server.Port));
        client.Send([1, 2, 3], target);
        var (length, from) = ReceiveAll(server, 1).Single();
        server.Send([4], from);
        var answer = ReceiveAll(client, 1).Single();

        await Assert.That(length).IsEqualTo(3);
        await Assert
            .That(from.ToString())
            .IsEqualTo(new IPEndPoint(IPAddress.Parse(address), client.Port).ToString());
        await Assert.That(answer).IsEqualTo((1, target));
    }

    [Test]
    [DisplayName("M7: on a system without IPv6 a socket still serves IPv4")]
    public async Task WithoutV6()
    {
        using var server = new UdpSocket(
            new(IPAddress.IPv6Any, 0),
            1 << 16,
            AddressFamily.InterNetwork
        );
        using var client = Open();
        var target = NetAddress.From(new IPEndPoint(IPAddress.Loopback, server.Port));
        client.Send([1, 2, 3], target);
        var (length, from) = ReceiveAll(server, 1).Single();
        server.Send(new byte[ShortPacket.Datagram], from);
        server.Send([5], NetAddress.From(new IPEndPoint(IPAddress.IPv6Loopback, client.Port)));
        var answer = ReceiveAll(client, 1).Single();

        await Assert.That(length).IsEqualTo(3);
        await Assert
            .That(from)
            .IsEqualTo(NetAddress.From(new IPEndPoint(IPAddress.Loopback, client.Port)));
        await Assert.That(answer).IsEqualTo((ShortPacket.Datagram, target));
    }

    [Test]
    [DisplayName("An empty packet is taken like any other, and hides none behind it")]
    public async Task Empty()
    {
        using var server = Open();
        using var stranger = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Dgram,
            ProtocolType.Udp
        );
        var target = new IPEndPoint(IPAddress.Loopback, server.Port);
        stranger.SendTo([], target);
        stranger.SendTo([1], target);
        var lengths = ReceiveAll(server, 2).Select(packet => packet.Length).ToList();

        await Assert.That(lengths).IsEquivalentTo([0, 1], CollectionOrdering.Matching);
    }

    [Test]
    [DisplayName("A run of packets arrives as single packets, the last one short")]
    public async Task Runs()
    {
        using var server = Open();
        using var client = Open();
        var target = NetAddress.From(new IPEndPoint(IPAddress.Loopback, server.Port));
        client.Send(new byte[UdpSocket.LargestRun - 100], target);
        var lengths = ReceiveAll(server, 48).Select(packet => packet.Length).ToList();

        await Assert.That(lengths.Count).IsEqualTo(48);
        await Assert
            .That(lengths[..47].TrueForAll(length => length == ShortPacket.Datagram))
            .IsTrue();
        await Assert.That(lengths[47]).IsEqualTo(ShortPacket.Datagram - 100);
    }

    [Test]
    [DisplayName("A socket says how large its buffers are, not how large the system makes them")]
    public async Task Buffers()
    {
        using var socket = new UdpSocket(new IPEndPoint(IPAddress.IPv6Loopback, 0), 1 << 16);

        await Assert.That(socket.BufferBytes).IsEqualTo(1 << 16);
    }

    [Test]
    [DisplayName("RFC 9000 §14: nothing is ever sent in fragments")]
    public async Task NeverFragments()
    {
        using var udp = Open();
        var socket = SocketOf(udp);
        var (v4, v6, on) =
            OperatingSystem.IsWindows() ? (14, 14, 1)
            : OperatingSystem.IsMacOS() ? (-1, 62, 1)
            : (10, 23, 3);

        await Assert.That(v4 < 0 ? on : Read(socket, 0, v4)).IsEqualTo(on);
        await Assert.That(Read(socket, 41, v6)).IsEqualTo(on);
    }

    [Test]
    [DisplayName(
        "A packet to a port nobody has, or to an address nobody can have, disturbs nothing"
    )]
    public async Task NobodyThere()
    {
        using var server = Open();
        using var client = Open();
        int gone;
        using (var closing = Open())
            gone = closing.Port;
        client.Send([1], NetAddress.From(new IPEndPoint(IPAddress.Loopback, gone)));
        Thread.Sleep(20);
        var target = NetAddress.From(new IPEndPoint(IPAddress.Loopback, server.Port));
        client.Send([1, 2], target);
        client.TryReceive(new byte[10], out _, out _);
        client.Send([1], default);
        client.Send(new byte[5_000], new NetAddress(0, 0));
        var nowhere = NetAddress.From(new IPEndPoint(IPAddress.Broadcast, 9));
        SocketError[] refused =
        [
            client.Send([1], nowhere),
            client.Send(new byte[5_000], nowhere),
            client.Send([1], target),
        ];

        await Assert.That(refused[2]).IsEqualTo(SocketError.Success);
        // Windows takes a broadcast nobody allowed, and drops it.
        if (OperatingSystem.IsLinux())
            await Assert.That(refused[..2]).All(one => one == SocketError.AccessDenied);
        await Assert.That(ReceiveAll(server, 1)[0].Length).IsEqualTo(2);
        await Assert.That(client.CanSegment).IsEqualTo(OperatingSystem.IsLinux());
    }

    [Test]
    [RunOn(TUnit.Core.Enums.OS.Linux)]
    [DisplayName("A socket that the system took away is dead, and has nothing to read any more")]
    public async Task TakenAway()
    {
        using var udp = Open();
        SocketOf(udp).Dispose();
        // Linux says of one that was never connected what iOS says of one it took: always something to read, and an error for whoever does.
        SocketOf(udp) = new Socket(
            AddressFamily.InterNetworkV6,
            SocketType.Stream,
            ProtocolType.Tcp
        );
        var seemsToHaveSome = udp.Wait(0);
        var hasSome = udp.TryReceive(new byte[10], out _, out _);

        await Assert.That(seemsToHaveSome).IsTrue();
        await Assert.That(hasSome).IsFalse();
        await Assert.That(udp.IsDead).IsTrue();
        await Assert.That(udp.Wait(0)).IsFalse();
    }

    [Test]
    [RunOn(TUnit.Core.Enums.OS.Linux)]
    [DisplayName("An error that somebody else can cause ends no socket")]
    public async Task Reported()
    {
        using var udp = Open();
        using var peer = new Socket(
            AddressFamily.InterNetworkV6,
            SocketType.Dgram,
            ProtocolType.Udp
        );
        var at = new IPEndPoint(IPAddress.IPv6Loopback, Endpoints.BothFamilies.FreePort());
        // Only a connected one hears that nobody is there.
        SocketOf(udp).Connect(at);
        udp.Send([1], NetAddress.From(at));
        peer.Bind(at);
        peer.SendTo([1, 2], new IPEndPoint(IPAddress.IPv6Loopback, udp.Port));
        var lengths = ReceiveAll(udp, 2).Select(packet => packet.Length).ToList();

        await Assert.That(lengths).IsEquivalentTo([0, 2], CollectionOrdering.Matching);
    }

    [Test]
    [DisplayName("M7: a flood on one family does not keep the other from being read")]
    public async Task TakesTurns()
    {
        using var pair = UdpPair.Open(
            new IPEndPoint(IPAddress.Loopback, 0),
            new IPEndPoint(IPAddress.IPv6Loopback, 0),
            1 << 18
        );
        using var client = Open();
        foreach (var flooded in (IPAddress[])[IPAddress.Loopback, IPAddress.IPv6Loopback])
        {
            var other = flooded.Equals(IPAddress.Loopback)
                ? IPAddress.IPv6Loopback
                : IPAddress.Loopback;
            for (var i = 0; i < 100; i++)
                client.Send([1], NetAddress.From(new IPEndPoint(flooded, pair.Port)));
            client.Send([1, 2], NetAddress.From(new IPEndPoint(other, pair.Port)));
            var buffer = new byte[10];
            var before = 0;
            while (pair.TryReceive(buffer, out var length, out _) && length == 1)
                before++;
            while (pair.TryReceive(buffer, out _, out _)) { }

            await Assert.That(before).IsLessThan(50);
        }
    }

    [Test]
    [RunOn(TUnit.Core.Enums.OS.Linux)]
    [DisplayName(
        "A route that refuses to split still gets every packet, and splitting is tried again later"
    )]
    public async Task RefusesToSplit()
    {
        using var server = Open();
        using var elsewhere = Open();
        using var client = Open();
        var target = NetAddress.From(new IPEndPoint(IPAddress.Loopback, server.Port));
        var sink = NetAddress.From(new IPEndPoint(IPAddress.Loopback, elsewhere.Port));
        var run = new byte[ShortPacket.Datagram + 1];
        Refuse(true);
        client.Send(run, target);
        var pieces = ReceiveAll(server, 2).Count;
        var isSplitting = client.CanSegment;
        Refuse(false);
        for (var i = 0; i < 20_000 && !client.CanSegment; i++)
            client.Send(run, sink);
        var isTriedAgain = client.CanSegment;
        Refuse(true);
        client.Send([1], target);

        await Assert.That(pieces).IsEqualTo(2);
        await Assert.That(isSplitting).IsFalse();
        await Assert.That(isTriedAgain).IsTrue();
        await Assert.That(ReceiveAll(server, 1).Count).IsEqualTo(1);

        // SO_NO_CHECK: Linux splits nothing without a checksum, and refuses single packets too while the socket asks for it.
        void Refuse(bool isOn) =>
            SocketOf(client).SetRawSocketOption(1, 11, BitConverter.GetBytes(isOn ? 1 : 0));
    }

    [Test]
    [RunOn(TUnit.Core.Enums.OS.Windows)]
    [DisplayName("While a socket is open, a wait of a millisecond is not rounded up to 15")]
    public async Task WaitsBriefly()
    {
        using var open = Open();
        var bell = new Doorbell<Hardware>("bell", 0);
        var took = new List<double>();
        for (var i = 0; i < 51; i++)
        {
            var began = Stopwatch.GetTimestamp();
            bell.Park(1);
            took.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
        }

        await Assert.That(took.Order().ElementAt(25)).IsLessThan(8);
    }

    [Test]
    [DisplayName("Sending and receiving allocate nothing")]
    public async Task Allocates()
    {
        using var server = Open();
        using var client = Open();
        var target = NetAddress.From(new IPEndPoint(IPAddress.Loopback, server.Port));
        var buffer = new byte[2_048];
        var received = 0;
        var allocated = Allocations.PerCall(() =>
        {
            client.Send(buffer.AsSpan(0, 1_200), target);
            server.Wait(1_000_000);
            while (server.TryReceive(buffer, out _, out _))
                received++;
        });

        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(received).IsGreaterThan(0);
    }
}
