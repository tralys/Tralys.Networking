using System.Collections.Concurrent;
using System.Net;
using Tralys.Networking.Endpoints;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Links;
using Tralys.Networking.Tests.Simulated;
using Tralys.Networking.WebSockets;

namespace Tralys.Networking.Tests.Endpoints;

[ParallelGroup(RealTime.Group)]
public class ReasonTests
{
    [Test]
    [DisplayName("A client is told what is wrong with the server's certificate, and logs it")]
    public async Task WrongName()
    {
        using var certificates = new Certificates();
        using var certificate = certificates.Issue("game.test");
        using var place = new RealPlace(options =>
            options with
            {
                Certificate = certificate,
                UdpPorts = [],
            }
        );
        var told = new ConcurrentQueue<string>();
        var (_, heard, _) = place.Connect(
            options => options with { Roots = [certificates.Root], Log = told.Enqueue },
            new NetEndpoint("game.localhost", place.Server.LocalEndPoint.Port)
        );
        place.Until(() => heard.Count > 0);

        await Assert.That(heard[0].Text).Contains("certificate");
        await Assert.That(told.Any(line => line.Contains(heard[0].Text))).IsTrue();
    }

    [Test]
    [DisplayName(
        "A client without the certificate its server asks for is told that something was wrong, and the server's log says what"
    )]
    public async Task NoneShown()
    {
        using var certificates = new Certificates();
        var told = new ConcurrentQueue<string>();
        using var place = new RealPlace(options =>
            options with
            {
                ClientRoots = [certificates.Root],
                Listen = new IPEndPoint(IPAddress.Loopback, BothFamilies.FreePort()),
                Log = told.Enqueue,
            }
        );
        var (_, heard, _) = place.Connect();
        // Where TLS refuses the client before its handshake is over, it asks again for half of its time.
        place.Until(() => heard.Has(ReceivedKind.Down), seconds: 20);
        place.Until(() => told.Any(IsWhy));

        await Assert.That(heard[^1].Text).IsNotEmpty();
        await Assert.That(heard[^1].Text).DoesNotContain("without saying why");
        await Assert.That(told.Count(IsWhy)).IsEqualTo(1);

        static bool IsWhy(string line) => line.Contains("TLS with a client");
    }

    [Test]
    [DisplayName(
        "A login that its server's drain cuts short always comes with a reason, however far it had got"
    )]
    public async Task CutShort()
    {
        const uint reason = 5;
        using var place = new SimPlace(3);
        for (var i = 0; i < 60; i++)
        {
            place.Connect(new SimPath { Delay = TimeSpan.FromMilliseconds(20) });
            place.Pass(TimeSpan.FromMilliseconds(5));
        }
        place.Server.BeginDrain(reason, TimeSpan.FromSeconds(5));
        place.Until(() => place.Clients.TrueForAll(client => client.IsDown));
        var cutShort = place.Clients.FindAll(client => !client.IsUp);

        await Assert.That(cutShort.Count).IsGreaterThan(20);
        await Assert
            .That(cutShort.FindAll(one => one.Heard[^1] is { Text: "", Reason: not reason }))
            .IsEmpty();
    }

    [Test]
    [DisplayName("A login that runs out of time says what went wrong on the way when it is known")]
    public async Task NobodyThere()
    {
        using var place = new SimPlace(1);
        var client = place.Connect(host: "elsewhere");
        place.Until(() => client.IsDown);

        await Assert.That(client.Heard[^1].Cause).IsEqualTo(DownCause.Timeout);
        await Assert.That(client.Heard[^1].Text).Contains("nobody is there");
    }

    [Test]
    [DisplayName("What a stranger answers is cut short in a log line, and cannot begin another")]
    public async Task CleanLines()
    {
        using var place = new RealPlace();
        using var site = new Site(
            IPAddress.Loopback,
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                + $"Sec-WebSocket-Accept: \u001b[2J{new string('x', 5_000)}\r\n\r\n"
        );
        var told = new ConcurrentQueue<string>();
        var uri = new Uri($"ws://127.0.0.1:{site.Port}/game");
        place.Connect(options => WebSocketClient.Over(options with { Log = told.Enqueue }, uri));
        place.Until(() => told.Count > 1);
        var lines = string.Concat(told);

        await Assert.That(lines).Contains("[2Jx");
        await Assert.That(lines.Any(char.IsControl)).IsFalse();
        await Assert.That(lines.Length).IsLessThan(1_000);
    }

    [Test]
    [DisplayName("Strangers who fail in many ways fill no log, and the next minute is told again")]
    public async Task FewAMinute()
    {
        var told = new List<string>();
        var time = new Hands();
        var counters = new Counters(told.Add, time);
        FailInEveryWay();
        FailInEveryWay();
        var first = told.Count;
        time.Pass(61);
        FailInEveryWay();

        await Assert.That(first).IsEqualTo(4);
        await Assert.That(told.Count).IsEqualTo(8);

        void FailInEveryWay()
        {
            for (var way = 0; way < 100; way++)
                counters.TellWhy($"way {way}");
        }
    }

    [Test]
    [DisplayName("Both ends log why a WebSocket was refused, and nothing that its address hides")]
    public async Task RefusedWebSocket()
    {
        var told = new ConcurrentQueue<string>();
        using var place = new RealPlace(options => options with { Log = told.Enqueue });
        using var listener = new WebSocketListener(
            place.Server,
            new WebSocketListenerOptions
            {
                Listen = new IPEndPoint(IPAddress.Loopback, 0),
                Path = "/game",
            }
        );
        var uri = new Uri(
            $"ws://me:password@127.0.0.1:{listener.LocalEndPoint.Port}/other?ticket=secret"
        );
        var said = new ConcurrentQueue<string>();
        var (_, heard, _) = place.Connect(options =>
            WebSocketClient.Over(options with { Log = said.Enqueue }, uri)
        );
        place.Until(() => heard.Has(ReceivedKind.Down));
        var lines = string.Concat(said);

        await Assert.That(told.Any(line => line.Contains("404"))).IsTrue();
        await Assert.That(lines).Contains("/other failed");
        await Assert.That(lines).DoesNotContain("secret");
        await Assert.That(lines).DoesNotContain("password");
    }
}
