using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using Tralys.Networking.Dialling;
using Tralys.Networking.Links;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Endpoints;
using Tralys.Networking.Tests.Links;
using Tralys.Networking.WebSockets;

namespace Tralys.Networking.Tests.WebSockets;

[ParallelGroup(RealTime.Group)]
public class WebSocketTests
{
    const string Key = "dGhlIHNhbXBsZSBub25jZQ==";

    static WebSocketListener Open(RealPlace place, WebSocketListenerOptions? options = null) =>
        new(place.Server, options ?? BehindAProxy(BothFamilies.FreePort()));

    static WebSocketListenerOptions BehindAProxy(int port) =>
        new()
        {
            Listen = new IPEndPoint(IPAddress.Loopback, port),
            Path = "/game",
            AllowedOrigins = ["https://play.test"],
            TrustsForwardedFor = true,
        };

    [Test]
    [DisplayName(
        "H6: behind a proxy that ends TLS, only one certified by a root we name will do, or by the system's when we name none, and no address in its certificate is asked for anything: ours $isOurs, named $isNamed"
    )]
    [Arguments(true, true)]
    [Arguments(false, true)]
    [Arguments(false, false)]
    public async Task BehindTls(bool isOurs, bool isNamed)
    {
        var time = new BentTime();
        using var place = new RealPlace();
        using var ours = new Certificates();
        using var others = new Certificates("Another root");
        using var listener = Open(place);
        using var trap = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Stream,
            ProtocolType.Tcp
        );
        trap.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        trap.Listen();
        using var certificate = (isOurs ? ours : others).Issue(
            "localhost",
            issuerAt: $"http://{trap.LocalEndPoint}/ca.crt"
        );
        using var proxy = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Stream,
            ProtocolType.Tcp
        );
        proxy.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        proxy.Listen();
        var port = (proxy.LocalEndPoint as IPEndPoint)?.Port;
        var relaying = Relay();
        var (client, heard, _) = place.Connect(options =>
            WebSocketClient.Over(
                options with
                {
                    Roots = isNamed ? [ours.Root] : [],
                    Time = time,
                    Log = _ => time.Pass(8),
                },
                new Uri($"wss://localhost:{port}/game")
            )
        );
        place.Until(() => heard.Count > 0);
        client.Dispose();
        proxy.Dispose();
        await relaying;

        await Assert.That(heard[0].Kind).IsEqualTo(isOurs ? ReceivedKind.Up : ReceivedKind.Down);
        await Assert.That(heard[0].Cause).IsEqualTo(isOurs ? default : DownCause.Fault);
        await Assert.That(trap.Poll(0, SelectMode.SelectRead)).IsFalse();

        async Task Relay()
        {
            try
            {
                using var taken = await proxy.AcceptAsync();
                await using var near = new SslStream(new NetworkStream(taken));
                // Offline, or the proxy itself would ask for whoever signed it.
                await near.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = SslStreamCertificateContext.Create(
                            certificate,
                            null,
                            offline: true
                        ),
                    }
                );
                using var further = new TcpClient();
                await further.ConnectAsync(listener.LocalEndPoint);
                await using var far = further.GetStream();
                Task[] ways = [near.CopyToAsync(far), far.CopyToAsync(near)];
                await Task.WhenAny(ways);
                further.Close();
                taken.Close();
                await Task.WhenAll(ways);
            }
            // Either side hangs up when it likes.
            catch (Exception) { }
        }
    }

    [Test]
    [DisplayName(
        "A proxy whose TLS wants nothing to do with ours ends a login at once, as it does without a WebSocket"
    )]
    public async Task AlertedByProxy()
    {
        using var proxy = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Stream,
            ProtocolType.Tcp
        );
        proxy.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        proxy.Listen();
        using var place = new RealPlace();
        var port = (proxy.LocalEndPoint as IPEndPoint)?.Port;
        var refusing = Refuse();
        var (_, heard, _) = place.Connect(options =>
            WebSocketClient.Over(options, new Uri($"wss://127.0.0.1:{port}/game"))
        );
        var took = place.Until(() => heard.Count > 0, seconds: 20);
        await refusing;

        await Assert.That(heard[0].Cause).IsEqualTo(DownCause.Fault);
        await Assert.That(took.TotalSeconds).IsLessThan(5);

        async Task Refuse()
        {
            using var taken = await proxy.AcceptAsync();
            await taken.ReceiveAsync(new byte[4_000]);
            // A fatal alert: this version of TLS is not spoken here.
            await taken.SendAsync(new byte[] { 21, 3, 3, 0, 2, 2, 70 });
            taken.Shutdown(SocketShutdown.Send);
        }
    }

    static async Task<(string Status, string Head, Socket Socket)> Ask(
        WebSocketListener listener,
        string head
    )
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(listener.LocalEndPoint);
        await socket.SendAsync(Encoding.ASCII.GetBytes(head));
        var buffer = new byte[2_000];
        var length = await socket.ReceiveAsync(buffer);
        var answer = Encoding.ASCII.GetString(buffer, 0, length);
        return (answer.Split(' ') is [_, var status, ..] ? status : "", answer, socket);
    }

    static string Request(
        string path = "/game",
        string extra = "",
        string? without = null,
        string key = Key
    ) =>
        $"GET {path} HTTP/1.1\r\n"
        + string.Concat(
            new[]
            {
                "Host: a",
                "Upgrade: WebSocket",
                "Connection: keep-alive, Upgrade",
                "Sec-WebSocket-Version: 13",
                $"Sec-WebSocket-Key: {key}",
            }
                .Where(line =>
                    without is null || !line.StartsWith(without, StringComparison.Ordinal)
                )
                .Select(line => line + "\r\n")
        )
        + extra
        + "\r\n";

    [Test]
    [DisplayName("RFC 6455 §4.2: a request $what is answered with $status")]
    [Arguments("as a browser sends it", "Origin: https://play.test\r\n", "", "101")]
    [Arguments("from another site's page", "Origin: https://evil.test\r\n", "", "403")]
    [Arguments("that names no site", "", "", "101")]
    [Arguments("without an upgrade", "", "Upgrade", "400")]
    [Arguments("without the connection token", "", "Connection", "400")]
    [Arguments("without a key", "", "Sec-WebSocket-Key", "400")]
    [Arguments("without a version", "", "Sec-WebSocket-Version", "426")]
    [Arguments(
        "that lists its wishes in more lines than one",
        "Upgrade: h2c, websocket\r\nUpgrade: h2c\r\nConnection: Upgrade\r\nConnection: close\r\n",
        "Upgrade",
        "101"
    )]
    [Arguments("with nine kilobytes of cookies", "Cookie: {9000}\r\n", "", "101")]
    [Arguments("longer than any should be", "Cookie: {70000}\r\n", "", "431")]
    [Arguments(
        "with a line a proxy may read another way",
        "X-Forwarded-For: 1.2.3.4\r\nX-Forwarded-For : 6.6.6.6\r\n",
        "",
        "400"
    )]
    [Arguments(
        "with a line that goes on in the next",
        "X-Forwarded-For: 1.2.3.4\r\n X-Forwarded-For: 6.6.6.6\r\n",
        "",
        "400"
    )]
    [Arguments("whose proxy adds the port", "X-Forwarded-For: 1.2.3.4:55\r\n", "", "101")]
    [Arguments(
        "with a client address that is none",
        "X-Forwarded-For: 1.2.3.4, nonsense\r\n",
        "",
        "400"
    )]
    public async Task Answers(string what, string extra, string without, string status)
    {
        using var place = new RealPlace();
        using var listener = Open(place);
        var filled = extra
            .Replace("{9000}", new string('a', 9_000), StringComparison.Ordinal)
            .Replace("{70000}", new string('a', 70_000), StringComparison.Ordinal);
        var (got, head, socket) = await Ask(
            listener,
            Request(extra: filled, without: without.Length > 0 ? without : null)
        );
        socket.Dispose();

        await Assert.That(got).IsEqualTo(status);
        await Assert
            .That(
                head.Contains(
                    "Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=",
                    StringComparison.Ordinal
                )
            )
            .IsEqualTo(status == "101");
    }

    [Test]
    [DisplayName(
        "RFC 6455 §4.2: another path is 404, a short key 400, and a request cut in two is put together"
    )]
    public async Task Requests()
    {
        using var place = new RealPlace();
        using var listener = Open(place);
        var (path, _, first) = await Ask(listener, Request(path: "/other"));
        var (key, _, second) = await Ask(listener, Request(key: "c2hvcnQ="));
        var (nothing, _, fourth) = await Ask(listener, "GET HTTP/1.1\r\n\r\n");
        using var third = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Stream,
            ProtocolType.Tcp
        )
        {
            NoDelay = true,
        };
        await third.ConnectAsync(listener.LocalEndPoint);
        var whole = Encoding.ASCII.GetBytes(Request());
        await third.SendAsync(whole.AsMemory(..^2));
        await Task.Delay(50);
        await third.SendAsync(whole.AsMemory(^2..));
        var answer = new byte[500];
        var length = await third.ReceiveAsync(answer);
        first.Dispose();
        second.Dispose();
        fourth.Dispose();

        await Assert.That(path).IsEqualTo("404");
        await Assert.That(key).IsEqualTo("400");
        await Assert.That(nothing).IsEqualTo("400");
        await Assert.That(Encoding.ASCII.GetString(answer, 0, length)).StartsWith("HTTP/1.1 101");
    }

    [Test]
    [Category(Seeds.Category)]
    [DisplayName(
        "A request with bytes left out, said twice or changed is answered, or ends before it is one, and nothing else"
    )]
    public async Task AnyRequest()
    {
        var request = Encoding.ASCII.GetBytes(
            Request(extra: "Origin: https://play.test\r\nX-Forwarded-For: 9.9.9.9, 1.2.3.4:55\r\n")
        );
        var options = BehindAProxy(port: 0);
        var failures = new List<string>();
        var (welcome, refused) = (0, 0);
        foreach (var seed in Seeds.Scaled(10_000))
        {
            var bytes = Garbled.Make(request, new SimRandom(seed));
            using var stream = new MemoryStream();
            stream.Write(bytes);
            stream.Position = 0;
            try
            {
                await WebSocketHandshake.Answer(
                    stream,
                    options,
                    default,
                    _ => true,
                    _ => { },
                    CancellationToken.None
                );
                var answer = Encoding.ASCII.GetString(stream.ToArray().AsSpan(bytes.Length));
                welcome += answer.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) ? 1 : 0;
                refused += answer.StartsWith("HTTP/1.1 4", StringComparison.Ordinal) ? 1 : 0;
            }
            catch (IOException) { }
            catch (Exception thrown)
            {
                failures.Add($"seed {seed}, {Encoding.ASCII.GetString(bytes)}: {thrown}");
            }
        }

        await Assert.That(failures).IsEmpty();
        await Assert.That(welcome).IsGreaterThan(500);
        await Assert.That(refused).IsGreaterThan(2_000);
    }

    [Test]
    [DisplayName("A login that comes in one packet with its request is not lost")]
    public async Task ComesWithItsRequest()
    {
        using var place = new RealPlace();
        using var listener = Open(place);
        var hello = Prologue.Write(new Hello(Prologue.Version, 262_144, "test", [], []));
        using var socket = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Stream,
            ProtocolType.Tcp
        );
        await socket.ConnectAsync(listener.LocalEndPoint);
        await socket.SendAsync(
            (byte[])
                [
                    .. Encoding.ASCII.GetBytes(Request()),
                    0x82,
                    (byte)(0x80 | hello.Length),
                    0,
                    0,
                    0,
                    0,
                    .. hello,
                ]
        );
        place.Until(() => place.AtServer.Count > 0);

        await Assert.That(place.AtServer[0].Kind).IsEqualTo(ReceivedKind.Up);
    }

    [Test]
    [DisplayName("H4: limits count the address the proxy added last, and one over them hears 429")]
    public async Task CountsForwarded()
    {
        using var place = new RealPlace(options =>
            options with
            {
                Handshaking = new GateLimits(4, 4, 2),
                Time = new Hands(),
            }
        );
        using var listener = Open(place);
        var sockets = new List<Socket>();
        var statuses = new List<string>();
        foreach (var from in new[] { "9.9.9.9, 1.2.3.4", "1.2.3.4", "8.8.8.8, 1.2.3.4", "1.2.3.5" })
        {
            var (status, _, socket) = await Ask(
                listener,
                Request(extra: $"X-Forwarded-For: {from}\r\n")
            );
            statuses.Add(status);
            sockets.Add(socket);
        }
        foreach (var socket in sockets)
            socket.Dispose();

        await Assert
            .That(statuses)
            .IsEquivalentTo(
                ["101", "101", "429", "101"],
                TUnit.Assertions.Enums.CollectionOrdering.Matching
            );
    }

    [Test]
    [DisplayName("H4: however many ask at once, one address holds no more than its places")]
    public async Task AskTogether()
    {
        using var place = new RealPlace(options =>
            options with
            {
                NotLoggedIn = new GateLimits(8, 8, 4),
            }
        );
        using var listener = Open(place);
        var asked = await Task.WhenAll(
            Enumerable.Range(0, 60).Select(_ => Task.Run(() => Ask(listener, Request())))
        );
        for (var i = 0; i < 20; i++)
            place.Step();
        var connections = place.Server.Stats.Connections;
        foreach (var (_, _, socket) in asked)
            socket.Dispose();

        await Assert.That(connections).IsEqualTo(4);
    }

    [Test]
    [DisplayName(
        "H4: whoever goes on talking over a WebSocket keeps its place, however few may ask for one at once"
    )]
    public async Task KeepsTalking()
    {
        var time = new Hands();
        using var place = new RealPlace(options =>
            options with
            {
                NotLoggedIn = new GateLimits(4, 4, 2),
                Time = time,
            }
        );
        using var listener = Open(
            place,
            new WebSocketListenerOptions
            {
                Listen = new IPEndPoint(IPAddress.Loopback, 0),
                Path = "/game",
                TrustsForwardedFor = true,
                MostOpening = 2,
            }
        );
        var uri = new Uri($"ws://127.0.0.1:{listener.LocalEndPoint.Port}/game");
        var clients = Enumerable
            .Range(0, 2)
            .Select(_ => place.Connect(options => WebSocketClient.Over(options, uri)))
            .ToList();
        place.Until(() => place.AtServer.Count(ReceivedKind.Up) == 2);
        for (var i = 1; i <= 30; i++)
            Talk(i);
        var asking = Ask(listener, Request());
        place.Until(() => asking.IsCompleted);
        Talk(31);
        var (status, _, third) = await asking;
        third.Dispose();

        await Assert.That(status).IsEqualTo("429");
        await Assert.That(clients.Exists(one => one.Heard.Has(ReceivedKind.Down))).IsFalse();

        void Talk(int round)
        {
            // More would pass for a pause of the server, of which next to nothing counts.
            time.Pass(0.2);
            foreach (var (_, _, connection) in clients)
                connection.Append([1]);
            place.Until(() => place.AtServer.Count(ReceivedKind.Message) == 2 * round);
        }
    }

    [Test]
    [DisplayName(
        "H4: strangers that open connections and ask nothing keep nobody else out, behind a proxy or without one: $isProxied"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CrowdedByStrangers(bool isProxied)
    {
        using var place = new RealPlace(options =>
            options with
            {
                Handshaking = new GateLimits(5, 5, 5),
            }
        );
        using var listener = Open(
            place,
            new WebSocketListenerOptions
            {
                Listen = new IPEndPoint(IPAddress.Loopback, 0),
                Path = "/game",
                TrustsForwardedFor = isProxied,
                MostOpening = 5,
            }
        );
        var strangers = new List<Socket>();
        for (var i = 0; i < 20; i++)
        {
            var socket = new Socket(
                AddressFamily.InterNetwork,
                SocketType.Stream,
                ProtocolType.Tcp
            );
            await socket.ConnectAsync(listener.LocalEndPoint);
            strangers.Add(socket);
        }
        var (status, _, asked) = await Ask(listener, Request());
        asked.Dispose();
        foreach (var socket in strangers)
            socket.Dispose();

        await Assert.That(status).IsEqualTo("101");
    }

    [Test]
    [DisplayName(
        "H4: a stranger that loses its place before it has asked for anything is counted as turned away, behind a proxy or without one: $isProxied"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CountsTurnedAway(bool isProxied)
    {
        using var place = new RealPlace(options =>
            options with
            {
                NotLoggedIn = new GateLimits(2, 2, 2),
            }
        );
        using var listener = Open(
            place,
            new WebSocketListenerOptions
            {
                Listen = new IPEndPoint(IPAddress.Loopback, 0),
                Path = "/game",
                TrustsForwardedFor = isProxied,
                MostOpening = isProxied ? 2 : 100,
            }
        );
        var strangers = new List<Socket>();
        for (var i = 0; i < 6; i++)
        {
            var socket = new Socket(
                AddressFamily.InterNetwork,
                SocketType.Stream,
                ProtocolType.Tcp
            );
            await socket.ConnectAsync(listener.LocalEndPoint);
            strangers.Add(socket);
        }
        place.Until(() => place.Server.Stats.TurnedAway >= 4);
        foreach (var socket in strangers)
            socket.Dispose();

        await Assert.That(place.Server.Stats.TurnedAway).IsEqualTo(4);
    }

    [Test]
    [DisplayName(
        "A server that asks for certificates lets nobody in over a WebSocket, which can show none"
    )]
    public async Task AsksForCertificates()
    {
        using var certificates = new Certificates("Its own");
        using var place = new RealPlace(options =>
            options with
            {
                ClientRoots = [certificates.Root],
            }
        );

        await Assert.That(() => Open(place)).Throws<ArgumentException>();
    }

    [Test]
    [DisplayName("A path that no request can name is refused at once: $path")]
    [Arguments("/game?room=1")]
    [Arguments("/jögos")]
    public async Task UnreachablePath(string path)
    {
        using var place = new RealPlace();

        await Assert
            .That(() => Open(place, Reached(path: path)))
            .Throws<ArgumentException>()
            .WithMessageContaining("Path");
    }

    [Test]
    [DisplayName(
        "RFC 6454 §6.1: a site that no browser writes so is refused at once, or its pages would never get in: $origin"
    )]
    [Arguments("*")]
    [Arguments("https://play.test/")]
    [Arguments("https://play.test:443")]
    [Arguments("https://münchen.test")]
    public async Task UnreachableOrigin(string origin)
    {
        using var place = new RealPlace();

        await Assert
            .That(() => Open(place, Reached(origins: [origin])))
            .Throws<ArgumentException>()
            .WithMessageContaining("AllowedOrigins");
    }

    [Test]
    [DisplayName(
        "RFC 6454 §6.1: every way in which a browser writes a site may be allowed, that of an app's page included"
    )]
    public async Task ReachableOrigins()
    {
        using var place = new RealPlace();
        using var listener = Open(
            place,
            Reached(
                origins:
                [
                    "https://play.test",
                    "HTTPS://Play.Test",
                    "http://play.test:8080",
                    "http://127.0.0.1:81",
                    "http://[::1]:81",
                    "capacitor://localhost",
                    "null",
                ]
            )
        );
        var statuses = new List<string>();
        foreach (var origin in (string[])["http://[::1]:81", "capacitor://localhost", "null"])
        {
            var (status, _, socket) = await Ask(listener, Request(extra: $"Origin: {origin}\r\n"));
            statuses.Add(status);
            socket.Dispose();
        }

        await Assert.That(statuses).IsEquivalentTo(["101", "101", "101"]);
    }

    static WebSocketListenerOptions Reached(string path = "/game", string[]? origins = null) =>
        new()
        {
            Listen = new IPEndPoint(IPAddress.Loopback, 0),
            Path = path,
            AllowedOrigins = origins ?? [],
        };

    [Test]
    [DisplayName("An address that is no WebSocket's is refused before anybody dials it: $address")]
    [Arguments("https://play.test/game")]
    [Arguments("/game")]
    public async Task NoWebSocket(string address) =>
        await Assert
            .That(() => WebSocketClient.Over(new(), new Uri(address, UriKind.RelativeOrAbsolute)))
            .Throws<ArgumentException>();

    [Test]
    [DisplayName("A web page where the game should be ends the login at once")]
    public async Task SomeOtherSite()
    {
        using var place = new RealPlace();
        using var site = new Site(
            IPAddress.Loopback,
            "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nhi"
        );
        var (_, heard, _) = place.Connect(options =>
            WebSocketClient.Over(options, new Uri($"ws://127.0.0.1:{site.Port}/game"))
        );
        place.Until(() => heard.Has(ReceivedKind.Down), seconds: 5);

        await Assert.That(heard[^1].Text).Contains("200");
    }

    [Test]
    [DisplayName(
        "What a proxy answers while the server behind it restarts is no reason to give up, nor to wait for another address that says nothing: $hasSilent"
    )]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AsksAgain(bool hasSilent)
    {
        using var place = new RealPlace();
        using var proxy = new Site(
            IPAddress.IPv6Loopback,
            "HTTP/1.1 521 Web Server Is Down\r\nContent-Length: 0\r\n\r\n"
        );
        using var silent = hasSilent ? new Site(IPAddress.Loopback, null, proxy.Port) : null;
        var (_, heard, _) = place.Connect(options =>
            WebSocketClient.Over(
                options with
                {
                    Time = BentTime.Without(DialRounds.SilentAfter),
                },
                new Uri($"ws://localhost:{proxy.Port}/game")
            )
        );
        place.Until(() => proxy.Visits > 1 || heard.Count > 0);

        await Assert.That(proxy.Visits).IsGreaterThan(1);
    }

    [Test]
    [DisplayName(
        "Some other site at one address leaves the server at the other the time to come back"
    )]
    public async Task OtherAddressIsRestarting()
    {
        using var place = new RealPlace();
        using var site = new Site(IPAddress.IPv6Loopback, Site.NotFound);
        var said = 0;
        var (_, heard, _) = place.Connect(options =>
            WebSocketClient.Over(
                options with
                {
                    Log = _ => Interlocked.Increment(ref said),
                },
                new Uri($"ws://localhost:{site.Port}/game")
            )
        );
        place.Until(() => Volatile.Read(ref said) >= 2);
        using var back = new Site(IPAddress.Loopback, null, site.Port);
        place.Until(() => back.Visits > 0 || heard.Count > 0);

        await Assert.That(back.Visits).IsGreaterThan(0);
    }

    [Test]
    [DisplayName(
        "Some other site that is gone again leaves its address to the server, however late that comes back"
    )]
    public async Task OtherSiteIsGone()
    {
        using var place = new RealPlace();
        using var site = new Site(IPAddress.IPv6Loopback, Site.NotFound, mostVisits: 1);
        var time = new BentTime();
        var said = 0;
        var (_, heard, _) = place.Connect(options =>
            WebSocketClient.Over(
                options with
                {
                    Time = time,
                    // Both addresses have been asked once by then, and the other site is gone.
                    Log = _ => time.Pass(Interlocked.Increment(ref said) > 2 ? 8 : 0),
                },
                new Uri($"ws://localhost:{site.Port}/game")
            )
        );
        place.Until(() => Volatile.Read(ref said) >= 4 || heard.Count > 0);

        await Assert.That(site.Visits).IsEqualTo(1);
        await Assert.That(heard.Count).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "A server that hangs up because it stops is asked again when it is back, however late, though another address is some other site"
    )]
    public async Task HangsUpBesideAStranger()
    {
        using var place = new RealPlace();
        using var stopping = new Site(IPAddress.IPv6Loopback, answer: "", mostVisits: 1);
        using var site = new Site(IPAddress.Loopback, Site.NotFound, stopping.Port);
        var time = new BentTime();
        var said = 0;
        var back = default(Site);
        var (_, heard, _) = place.Connect(options =>
            WebSocketClient.Over(
                options with
                {
                    Time = time,
                    Log = _ =>
                    {
                        // Back before the client asks again, however slow the test's own thread is.
                        if (++said != 2)
                            return;
                        time.Pass(8);
                        Volatile.Write(ref back, new Site(IPAddress.IPv6Loopback, null, site.Port));
                    },
                },
                new Uri($"ws://localhost:{site.Port}/game")
            )
        );
        place.Until(() => Volatile.Read(ref back) is { Visits: > 0 } || heard.Count > 0);
        var visits = back?.Visits ?? 0;
        back?.Dispose();

        await Assert.That(visits).IsGreaterThan(0);
    }

    [Test]
    [DisplayName("The second address of a name gets its turn when the first $what")]
    [Arguments("takes the connection and says nothing", null)]
    [Arguments("is some other site", Site.NotFound)]
    public async Task OtherAddress(string what, string? answer)
    {
        using var place = new RealPlace();
        using var listener = Open(place);
        var port = listener.LocalEndPoint.Port;
        using var wrong = new Site(IPAddress.IPv6Loopback, answer, port);
        var (_, heard, _) = place.Connect(options =>
            WebSocketClient.Over(
                options with
                {
                    Time = answer is null
                        ? BentTime.Without(DialRounds.SilentAfter)
                        : TimeProvider.System,
                },
                new Uri($"ws://localhost:{port}/game")
            )
        );
        place.Until(() => heard.Count > 0);

        await Assert.That(heard[0].Kind).IsEqualTo(ReceivedKind.Up);
        await Assert.That(wrong.Visits).IsGreaterThan(0);
    }

    [Test]
    [DisplayName(
        "What asking again will not change is said though the name's other address does not answer"
    )]
    public async Task OtherAddressIsDead()
    {
        using var place = new RealPlace();
        using var listener = Open(place);
        var port = listener.LocalEndPoint.Port;
        using var dead = new SwallowingAddress(port);
        var time = BentTime.Without(DialRounds.FirstPatience);
        var (_, heard, _) = place.Connect(options =>
            WebSocketClient.Over(
                options with
                {
                    Time = time,
                    Log = _ => time.Pass(5),
                },
                new Uri($"ws://localhost:{port}/other")
            )
        );
        place.Until(() => heard.Has(ReceivedKind.Down));

        await Assert.That(heard[^1].Text).Contains("404");
    }

    [Test]
    [DisplayName("What asking again will not change ends the login at once, and says what it was")]
    public async Task WrongPath()
    {
        using var place = new RealPlace();
        using var listener = Open(place);
        var uri = new Uri($"ws://127.0.0.1:{listener.LocalEndPoint.Port}/other");
        var (_, heard, _) = place.Connect(options => WebSocketClient.Over(options, uri));
        var took = place.Until(() => heard.Has(ReceivedKind.Down));

        await Assert.That(took.TotalSeconds).IsLessThan(3);
        await Assert.That(heard[^1].Text).Contains("404");
    }

    [Test]
    [DisplayName("What is no login ends the connection at once: $what")]
    [Arguments("text", "8182000000004142")]
    [Arguments("bytes that are not ours", "8288000000004142434445464748")]
    [Arguments("a hundred empty pieces", "")]
    public async Task Nonsense(string what, string frame)
    {
        using var place = new RealPlace();
        using var listener = Open(place);
        var (_, _, socket) = await Ask(listener, Request());
        var bytes =
            frame.Length > 0
                ? Convert.FromHexString(frame)
                :
                [
                    0x02,
                    0x80,
                    0,
                    0,
                    0,
                    0,
                    .. Enumerable
                        .Range(0, 100)
                        .SelectMany(_ => new byte[] { 0x00, 0x80, 0, 0, 0, 0 }),
                ];
        await socket.SendAsync(bytes);
        var goodbye = HearEnd(socket);
        // Sooner than a client that says nothing would be let go.
        place.Until(() => goodbye.IsCompleted, seconds: 5);
        socket.Dispose();
        place.Until(() => place.Server.Stats.Connections == 0);

        await Assert.That(place.AtServer).IsEmpty();
    }

    // Until the other side has said that it is done, or is gone.
    static async Task HearEnd(Socket socket)
    {
        var bytes = new byte[100];
        try
        {
            while (await socket.ReceiveAsync(bytes) > 0 && bytes[0] != 0x88) { }
        }
        catch (SocketException) { }
    }
}
