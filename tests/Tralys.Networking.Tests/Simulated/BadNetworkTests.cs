using System.Net.Sockets;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Endpoints;
using Tralys.Networking.WebSockets;

namespace Tralys.Networking.Tests.Simulated;

public class BadNetworkTests
{
    static readonly SimPath near = new() { Delay = TimeSpan.FromMilliseconds(1) };
    static readonly SimPath far = new() { Delay = TimeSpan.FromMilliseconds(100) };

    static List<int> Numbers(List<Heard> heard) =>
        [
            .. heard
                .Where(one => one.Kind == ReceivedKind.Message)
                .Select(one => BitConverter.ToInt32(one.Bytes)),
        ];

    [Test]
    [DisplayName("A bad network delays a login and everything after it, both ways: UDP $passesUdp")]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Delays(bool passesUdp)
    {
        using var place = new SimPlace(80);
        var bad = new BadNetwork(far with { PassesUdp = passesUdp });
        var client = place.Connect(near, bad.Attach);
        var reached = place.Until(() => place.Server.Stats.NotLoggedIn > 0);
        var server = place.LogIn(client);
        place.Pass(TimeSpan.FromSeconds(4));
        var began = place.Now;
        server.Append([1]);
        client.Connection.Append([1]);
        var (down, up) = (TimeSpan.Zero, TimeSpan.Zero);
        place.Until(() =>
        {
            if (down == default && client.Heard.Has(ReceivedKind.Message))
                down = place.Now - began;
            if (up == default && place.AtServer.Has(ReceivedKind.Message))
                up = place.Now - began;
            return down != default && up != default;
        });

        await Assert.That(client.Connection.Stats.IsOnUdp).IsEqualTo(passesUdp);
        await Assert.That(reached.TotalMilliseconds).IsBetween(500, 530);
        await Assert.That(down.TotalMilliseconds).IsBetween(100, 120);
        await Assert.That(up.TotalMilliseconds).IsBetween(100, 120);
    }

    [Test]
    [DisplayName("A bad network loses UDP packets both ways")]
    public async Task Loses()
    {
        using var place = new SimPlace(81);
        var bad = new BadNetwork(far with { LossPercent = 10 });
        var client = place.Connect(near, bad.Attach);
        var server = place.LogIn(client);
        server.Admit();
        for (var i = 0; i < 100; i++)
        {
            server.Append(new byte[10_000]);
            client.Connection.Append(new byte[10_000]);
            place.Pass(TimeSpan.FromMilliseconds(100));
        }
        var (down, up) = (server.Stats, client.Connection.Stats);

        await Assert.That((double)down.PacketsLost / down.PacketsSent).IsBetween(0.05, 0.15);
        await Assert.That((double)up.PacketsLost / up.PacketsSent).IsBetween(0.05, 0.15);
    }

    [Test]
    [DisplayName(
        "Over TLS a bad network neither loses nor reorders anything, passes nothing while it is down, and goes on once it is up"
    )]
    public async Task HoldsTls()
    {
        using var place = new SimPlace(82);
        var path = far with { Jitter = far.Delay, LossPercent = 20, PassesUdp = false };
        var bad = new BadNetwork(path);
        var client = place.Connect(near, bad.Attach);
        var server = place.LogIn(client);
        var sent = 0;
        void Talk()
        {
            for (var i = 0; i < 40; i++)
            {
                server.Append(BitConverter.GetBytes(sent));
                client.Connection.Append(BitConverter.GetBytes(sent++));
                place.Pass(TimeSpan.FromMilliseconds(10));
            }
        }
        Talk();
        bad.Path = path with { IsUp = false };
        var before = client.Heard.Count + place.AtServer.Count;
        Talk();
        var whileDown = client.Heard.Count + place.AtServer.Count;
        bad.Path = path;
        Talk();
        place.Until(() => Numbers(client.Heard).Count == sent);
        place.Until(() => Numbers(place.AtServer).Count == sent);

        await Assert.That(whileDown).IsEqualTo(before);
        await Assert.That(Numbers(client.Heard).SequenceEqual(Enumerable.Range(0, sent))).IsTrue();
        await Assert
            .That(Numbers(place.AtServer).SequenceEqual(Enumerable.Range(0, sent)))
            .IsTrue();
    }

    [Test]
    [DisplayName("A client dials nobody while a bad network is down, and logs in once it is up")]
    public async Task DialsOnceUp()
    {
        using var place = new SimPlace(83);
        var bad = new BadNetwork(far with { IsUp = false });
        var client = place.Connect(near, bad.Attach);
        place.Pass(TimeSpan.FromSeconds(5));
        var reached = place.Server.Stats.NotLoggedIn;
        bad.Path = far;
        var took = place.Until(() => client.IsUp);

        await Assert.That(reached).IsEqualTo(0);
        await Assert.That(took.TotalSeconds).IsLessThan(2);
    }

    [Test]
    [DisplayName("Each client has the whole rate of a bad network to itself")]
    public async Task OwnLines()
    {
        using var place = new SimPlace(84);
        var bad = new BadNetwork(far with { BytesPerSecond = 100_000 });
        List<SimGuest> clients =
        [
            .. Enumerable.Range(0, 5).Select(_ => place.Connect(near, bad.Attach)),
        ];
        place.Until(() => clients.TrueForAll(one => one.IsUp));
        foreach (var client in clients)
            for (var i = 0; i < 10; i++)
                client.Connection.Append(new byte[8_000]);
        var took = place.Until(() => place.AtServer.Count(ReceivedKind.Message) == 50);

        await Assert.That(took.TotalSeconds).IsLessThan(2);
    }

    [Test]
    [DisplayName(
        "What a client had sent before it was disposed still reaches its server: UDP $passesUdp"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task LastWords(bool passesUdp)
    {
        using var place = new SimPlace(85);
        var bad = new BadNetwork(far with { PassesUdp = passesUdp });
        var client = place.Connect(near, bad.Attach);
        place.LogIn(client);
        place.Pass(TimeSpan.FromSeconds(4));
        client.Connection.Append([7]);
        client.Client.Flush();
        client.Client.Pump();
        place.Remove(client);
        place.Pass(TimeSpan.FromSeconds(1));

        await Assert.That(place.AtServer.Exists(one => one.Bytes is [7])).IsTrue();
    }

    [Test]
    [DisplayName(
        "A session hears through a bad network that its socket leads nowhere, and opens another"
    )]
    public async Task HearsOfRefusal()
    {
        using var place = new SimPlace(86);
        var network = new TwoFamilies();
        var bad = new BadNetwork(far);
        var client = place.Connect(near, options => bad.Attach(network.Under(options)));
        place.LogIn(client);
        place.Pass(TimeSpan.FromSeconds(1));
        var before = network.Opened;
        network.Refuses = SocketError.NetworkUnreachable;
        client.Connection.Append([1]);
        // Silence would show after 2 s.
        place.Pass(TimeSpan.FromSeconds(1.5));

        await Assert.That(network.Opened).IsEqualTo(before + 1);
    }

    [Test]
    [DisplayName(
        "A bad network refuses the endpoints and logs the names that the one behind it does"
    )]
    public async Task AsTheOneBehind()
    {
        var bad = new BadNetwork(far);
        using var client = new NetClient(bad.Attach(new NetClientOptions()));
        var uri = new Uri("wss://game.test/play");
        var web = bad.Attach(WebSocketClient.Over(new NetClientOptions(), uri)).Network;

        await Assert.That(() => client.Connect(default, [])).Throws<ArgumentException>();
        await Assert.That(() => web.Check(default)).ThrowsNothing();
        await Assert.That(web.NameOf(default)).IsEqualTo(uri.AbsoluteUri);
    }
}
