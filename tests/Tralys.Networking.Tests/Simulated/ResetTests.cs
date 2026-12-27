using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Tralys.Networking.Endpoints;
using Tralys.Networking.Links;
using Tralys.Networking.Packets;
using Tralys.Networking.Testing;
using Tralys.Networking.Udp;

namespace Tralys.Networking.Tests.Simulated;

public class ResetTests
{
    const ushort Port = 5_816;

    static readonly SimPath wifi = new() { Delay = TimeSpan.FromMilliseconds(20) };
    static readonly byte[] key = Key(1);

    static byte[] Key(byte first) => [.. Enumerable.Range(first, 32).Select(i => (byte)i)];

    static SimPlace Open(ulong seed, int workers = 1) =>
        new(
            seed,
            options =>
                options with
                {
                    Workers = workers,
                    UdpPorts = [.. Enumerable.Range(Port, workers).Select(port => (ushort)port)],
                    ResetKey = key,
                }
        );

    [Test]
    [DisplayName(
        "H9: an idle client is Down a second after its server restarted with the same key, and as late as ever with another or none: $whose"
    )]
    [Arguments("the same", true)]
    [Arguments("another", false)]
    [Arguments("none", false)]
    public async Task Restarts(string whose, bool isTold)
    {
        using var place = Open(1);
        var client = place.Connect(wifi);
        place.LogIn(client);
        place.Pass(TimeSpan.FromSeconds(5.3));
        place.Restart(change: options =>
            options with
            {
                ResetKey =
                    whose == "the same" ? key
                    : whose == "another" ? Key(2)
                    : default(ReadOnlyMemory<byte>),
            }
        );
        var took = place.Until(() => client.IsDown);

        await Assert
            .That(client.Heard[^1].Cause)
            .IsEqualTo(isTold ? DownCause.Forgotten : DownCause.Timeout);
        await Assert.That(took.TotalSeconds).IsBetween(isTold ? 0 : 19.9, isTold ? 1.1 : 21.1);
    }

    [Test]
    [DisplayName(
        "H9: a client that looks for its server on several sockets hears by the first packet that reaches the new one, or by the next socket when it has moved meanwhile: $hasMoved"
    )]
    [Arguments(false, 0.4)]
    [Arguments(true, 1.1)]
    public async Task ComesBack(bool hasMoved, double most)
    {
        using var place = Open(2);
        var client = place.Connect(wifi);
        place.LogIn(client);
        client.Device.Path = wifi with { IsUp = false };
        place.Pass(TimeSpan.FromSeconds(1));
        place.Restart(away: TimeSpan.FromSeconds(6));
        client.Device.Path = wifi;
        if (hasMoved)
        {
            client.Device.Roam();
            client.Client.OnNetworkChanged();
        }
        var took = place.Until(() => client.IsDown);

        await Assert.That(client.Heard[^1].Cause).IsEqualTo(DownCause.Forgotten);
        await Assert.That(took.TotalSeconds).IsLessThan(most);
    }

    [Test]
    [DisplayName(
        "§4.6: a client that has used up the ids it logged in with hears of a restart by those it was given since"
    )]
    public async Task LaterIds()
    {
        using var place = Open(3);
        var client = place.Connect(wifi);
        var atServer = place.LogIn(client);
        for (var i = 0; i < 25; i++)
        {
            client.Device.Roam();
            client.Client.OnNetworkChanged();
            place.Until(() =>
                atServer.RemoteAddress.ToEndPoint().Address.Equals(client.Device.Address)
            );
            place.Pass(TimeSpan.FromSeconds(1));
        }
        place.Restart();
        var took = place.Until(() => client.IsDown);

        await Assert.That(client.Heard[^1].Cause).IsEqualTo(DownCause.Forgotten);
        await Assert.That(took.TotalSeconds).IsLessThan(1.1);
    }

    [Test]
    [DisplayName(
        "S5, H9: a client whose server restarts at whatever moment of its login is up on the new one or Down within two seconds, and says why"
    )]
    public async Task RestartsDuringLogin()
    {
        var wrong = new List<string>();
        var forgotten = 0;
        for (var moment = 0; moment < 400; moment += 5)
        {
            using var place = Open(4);
            var client = place.Connect(wifi);
            place.Pass(TimeSpan.FromMilliseconds(moment));
            if (client.IsUp)
                break;
            place.Restart();
            var took = place.Until(() => client.Heard.Count > 0);
            var isTold = client.Heard[0] is { Kind: ReceivedKind.Down, Text.Length: > 0 };
            forgotten += client.Heard[0].Cause == DownCause.Forgotten ? 1 : 0;
            if (took.TotalSeconds > 2 || !(client.IsUp || isTold))
                wrong.Add($"{moment} ms: {client.Heard[0]} after {took}");
        }

        await Assert.That(wrong).IsEmpty();
        await Assert.That(forgotten).IsGreaterThan(0);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §21.11: whoever sends a client's id to any port of its server gets nothing while the session is there"
    )]
    public async Task NoOracle()
    {
        using var place = Open(5, workers: 2);
        var tap = new Tap();
        var client = place.Connect(wifi, change: tap.Under);
        var atServer = place.LogIn(client);
        place.Pass(TimeSpan.FromSeconds(1));
        var stranger = new Stranger(place);
        var seen = tap.LastSent;
        seen[^1] ^= 1;
        foreach (var port in (int[])[Port, Port + 1])
            stranger.Send(seen, port);
        place.Pass(TimeSpan.FromSeconds(1));
        var answers = stranger.ReceiveAll();
        var isDown = client.IsDown;
        place.Restart();
        stranger.Send(seen, atServer.OfferedUdpPort);
        place.Pass(TimeSpan.FromMilliseconds(100));

        await Assert.That(answers).IsEmpty();
        await Assert.That(isDown).IsFalse();
        await Assert.That(stranger.TryReceive(out _)).IsTrue();
    }

    [Test]
    [DisplayName(
        "H9: a thousand clients of a server that was away for 5 s hear within a second and a half of its return, though a stranger sends it 10,000 made-up ids a second, and the stranger hears nothing"
    )]
    public async Task ManyHear()
    {
        const int many = 1_000;
        using var place = new SimPlace(
            6,
            options =>
                options with
                {
                    UdpPorts = [Port],
                    ResetKey = key,
                    NotLoggedIn = new GateLimits(many, many, many),
                    Handshaking = new GateLimits(many, many, many),
                }
        );
        for (var i = 0; i < many; i++)
            place.Connect(
                wifi,
                change: options =>
                    options with
                    {
                        Limits = new NetLimits(1 << 16, 1 << 14, 1 << 16),
                        ReceivedMessages = 16,
                        ReceivedBytes = 1 << 15,
                    }
            );
        place.Until(() => place.Clients.TrueForAll(client => client.IsUp));
        place.Restart(away: TimeSpan.FromSeconds(5));
        var stranger = new Stranger(place);
        var rng = new SimRandom(1);
        var took = place.Until(() =>
        {
            for (var i = 0; i < 50; i++)
            {
                var packet = new byte[60];
                rng.Fill(packet);
                packet[0] = HeaderFlags.Short;
                stranger.Send(packet, Port);
            }
            return place.Clients.TrueForAll(client => client.IsDown);
        });

        await Assert.That(took.TotalSeconds).IsLessThan(1.5);
        await Assert
            .That(place.Clients.TrueForAll(one => one.Heard[^1].Cause == DownCause.Forgotten))
            .IsTrue();
        await Assert.That(stranger.ReceiveAll().Count).IsLessThanOrEqualTo(2);
    }

    [Test]
    [DisplayName(
        "H9, §4.7: whoever has ids that are over gets a reset for each every 250 ms and 10,000 a second for all of them, each like a packet of its own"
    )]
    public async Task Limits()
    {
        using var place = Open(7);
        var stranger = new Stranger(place);
        using var ids = new IdKey(key, Port);
        var rng = new SimRandom(1);
        var one = Over();
        for (var i = 0; i < 199; i++)
        {
            stranger.Send(one, Port);
            place.Pass(TimeSpan.FromMilliseconds(5));
        }
        var forOne = stranger.ReceiveAll();
        for (var i = 0; i < 200; i++)
        {
            for (var each = 0; each < 150; each++)
                stranger.Send(Over(), Port);
            place.Pass(TimeSpan.FromMilliseconds(5));
        }
        var forMany = stranger.ReceiveAll();

        await Assert.That(forOne.Count).IsEqualTo(4);
        await Assert.That(forMany.Count).IsBetween(9_000, 11_500);
        await Assert
            .That(forMany.TrueForAll(one => (one[0] & HeaderFlags.Form) == HeaderFlags.Short))
            .IsTrue();
        await Assert
            .That(forOne.Select(one => Convert.ToHexString(one, 0, 8)).Distinct().Count())
            .IsEqualTo(forOne.Count);

        byte[] Over()
        {
            var packet = new byte[60];
            packet[0] = HeaderFlags.Short;
            BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(1), ids.Draw(rng.Fill));
            return packet;
        }
    }

    [Test]
    [DisplayName(
        "RFC 9000 §10.3.3: a reset is shorter than what it answers, and none answers what no client could have sent"
    )]
    public async Task Sizes()
    {
        var longHeader = new byte[1_200];
        longHeader[0] = 0xC0;
        var sizes = Enumerable
            .Range(0, 1_400)
            .Select(length =>
                StatelessReset.SizeFor(
                    length == 0 ? [] : [HeaderFlags.Short, .. new byte[length - 1]]
                )
            )
            .ToList();

        await Assert.That(sizes[..29].TrueForAll(size => size == 0)).IsTrue();
        await Assert.That(sizes[29..44].Index().All(one => one.Item == one.Index + 28)).IsTrue();
        await Assert.That(sizes[44..1_201].TrueForAll(size => size == 42)).IsTrue();
        await Assert.That(sizes[1_201..].TrueForAll(size => size == 0)).IsTrue();
        await Assert.That(StatelessReset.SizeFor(longHeader)).IsEqualTo(0);
    }

    sealed class Stranger(SimPlace place)
    {
        readonly byte[] buffer = new byte[ShortPacket.LargestReceived];

        readonly IUdpPort port =
            place
                .Network.Attach(new NetClientOptions(), place.Network.AddDevice(wifi))
                .Network.OpenUdp(IPAddress.Any, 0)
            ?? throw new InvalidOperationException("no port");

        readonly NetAddress server = NetAddress.From(place.Server.LocalEndPoint);

        public void Send(byte[] packet, int to) =>
            port.Send(packet, server with { Port = (ushort)to });

        public bool TryReceive(out byte[] packet)
        {
            var hasOne = port.TryReceive(buffer, out var length, out _);
            packet = buffer[..length];
            return hasOne;
        }

        public List<byte[]> ReceiveAll()
        {
            var all = new List<byte[]>();
            while (TryReceive(out var packet))
                all.Add(packet);
            return all;
        }
    }

    sealed class Tap : IClientNetwork
    {
        IClientNetwork inner = SystemNetwork.Instance;

        public byte[] LastSent { get; private set; } = [];

        public NetClientOptions Under(NetClientOptions options)
        {
            inner = options.Network;
            return options with { Network = this };
        }

        public IPAddress? SourceTo(NetAddress to) => inner.SourceTo(to);

        public Task<Dialled> Dial(
            NetEndpoint server,
            NetClientOptions options,
            CancellationToken stop
        ) => inner.Dial(server, options, stop);

        public IUdpPort? OpenUdp(IPAddress source, int bufferBytes) =>
            inner.OpenUdp(source, bufferBytes) is { } port ? new Tapped(this, port) : null;

        sealed class Tapped(Tap tap, IUdpPort port) : IUdpPort
        {
            public int Port => port.Port;
            public bool IsDead => false;

            public bool Wait(int microseconds) => port.Wait(microseconds);

            public bool TryReceive(Span<byte> target, out int length, out NetAddress sender) =>
                port.TryReceive(target, out length, out sender);

            public SocketError Send(ReadOnlySpan<byte> run, NetAddress target)
            {
                tap.LastSent = run.ToArray();
                return port.Send(run, target);
            }

            public void Dispose() => port.Dispose();
        }
    }
}
