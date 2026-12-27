using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using Tralys.Networking.Dialling;
using Tralys.Networking.Endpoints;
using Tralys.Networking.Links;
using Tralys.Networking.Paths;
using Tralys.Networking.Tests.Links;
using Tralys.Networking.Udp;
using Tralys.Networking.WebSockets;

namespace Tralys.Networking.Tests.Endpoints;

[ParallelGroup(RealTime.Group)]
public class EndpointTests
{
    [Test]
    [DisplayName("$what is told why, and the server's loop never hears of it")]
    [Arguments("a client of another schema", true)]
    [Arguments("a client the application refuses", false)]
    public async Task Refused(string what, bool isOutdated)
    {
        using var place = new RealPlace(options =>
            options with
            {
                Fingerprints = [1, 2],
                OutdatedText = "update me",
                Judge = hello => hello.BuildId == "test" ? new Refusal(9, "not you") : null,
            }
        );
        var (_, heard, _) = place.Connect(options =>
            options with
            {
                Fingerprints = isOutdated ? [1, 3] : [1, 2],
            }
        );
        place.Until(() => heard.Count > 0);
        var (cause, reason, text) = (heard[0].Cause, heard[0].Reason, heard[0].Text);

        await Assert.That(cause).IsEqualTo(DownCause.Refused);
        await Assert.That(reason).IsEqualTo(isOutdated ? NetReason.Outdated : 9U);
        await Assert.That(text).IsEqualTo(isOutdated ? "update me" : "not you");
        await Assert.That(place.AtServer).IsEmpty();
        await Assert.That(place.Server.Stats.Refused).IsEqualTo(1);
    }

    [Test]
    [DisplayName(
        "A client whose UDP goes nowhere, or is answered from another address, plays on over TLS after 3 s: answered $isAnswered"
    )]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BlockedUdp(bool isAnswered)
    {
        using var published = new UdpSocket(new IPEndPoint(IPAddress.IPv6Any, 0), 1 << 16);
        using var stranger = new UdpSocket(new IPEndPoint(IPAddress.IPv6Any, 0), 1 << 16);
        var realPort = BothFamilies.FreePort();
        using var place = new RealPlace(options =>
            options with
            {
                UdpPorts = [(ushort)realPort],
                PublishedUdpPorts = [(ushort)published.Port],
            }
        );
        var tap = new UdpTap(hasUdp: true);
        var (_, heard, connection) = place.Connect(options => options with { Network = tap });
        var client = default(NetAddress);
        var server = NetAddress.From(new IPEndPoint(IPAddress.IPv6Loopback, realPort));
        var buffer = new byte[2_000];
        var took = place.Until(() =>
        {
            while (isAnswered && published.TryReceive(buffer, out var length, out var from))
            {
                client = from;
                stranger.Send(buffer.AsSpan(0, length), server);
            }
            while (isAnswered && stranger.TryReceive(buffer, out var length, out _))
                stranger.Send(buffer.AsSpan(0, length), client);
            return heard.Has(ReceivedKind.Up);
        });
        connection.Append([1, 2, 3]);
        place.Until(() => place.AtServer.Has(ReceivedKind.Message));

        await Assert.That(took.TotalMilliseconds).IsGreaterThan(2_900);
        await Assert.That(tap.Open).IsEqualTo(0);
        await Assert.That(connection.Stats.IsOnUdp).IsFalse();
        await Assert
            .That((int)place.AtServer[0].Connection.OfferedUdpPort)
            .IsEqualTo(published.Port);
    }

    [Test]
    [DisplayName(
        "H7: a server is checked by our roots and the name it was dialled by, though that name leads to this machine: ours $isOurs"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ChecksServer(bool isOurs)
    {
        // Not one of the names that are exempt.
        const string name = "game.localhost";
        using var certificates = new Certificates();
        using var others = new Certificates();
        using var certificate = certificates.Issue(name);
        using var place = new RealPlace(options =>
            options with
            {
                Certificate = certificate,
                UdpPorts = [],
            }
        );
        var (_, heard, _) = place.Connect(
            options => options with { Roots = [(isOurs ? certificates : others).Root] },
            new NetEndpoint(name, place.Server.LocalEndPoint.Port)
        );
        place.Until(() => heard.Count > 0);

        await Assert.That(heard[0].Kind).IsEqualTo(isOurs ? ReceivedKind.Up : ReceivedKind.Down);
        await Assert.That(heard[0].Cause).IsEqualTo(isOurs ? default : DownCause.Fault);
    }

    [Test]
    [DisplayName("H4: a stranger that does not speak TLS is cut off, not waited for")]
    public async Task ResetsStrangers()
    {
        using var place = new RealPlace(options => options with { UdpPorts = [] });
        using var stranger = new TcpClient(AddressFamily.InterNetworkV6);
        stranger.Connect(IPAddress.IPv6Loopback, place.Server.LocalEndPoint.Port);
        var stream = stranger.GetStream();
        // Longer than a TLS record's header, or it may still become one.
        stream.Write("hello, is anybody there?"u8);
        var began = Stopwatch.GetTimestamp();

        var cut = await Assert.ThrowsAsync<IOException>(async () =>
        {
            while (await stream.ReadAsync(new byte[256]) > 0) { }
        });
        var took = Stopwatch.GetElapsedTime(began);

        await Assert.That(took.TotalSeconds).IsLessThan(5);
        await Assert
            .That((cut?.InnerException as SocketException)?.SocketErrorCode)
            .IsEqualTo(SocketError.ConnectionReset);
    }

    [Test]
    [DisplayName("A client that TLS refuses is told why, and no reset overtakes that")]
    public async Task ToldWhy()
    {
        using var certificates = new Certificates();
        using var place = new RealPlace(options =>
            options with
            {
                ClientRoots = [certificates.Root],
                UdpPorts = [],
            }
        );
        using var client = new TcpClient(AddressFamily.InterNetworkV6);
        client.Connect(IPAddress.IPv6Loopback, place.Server.LocalEndPoint.Port);
        await using var tls = new SslStream(
            client.GetStream(),
            leaveInnerStreamOpen: true,
            (_, _, _, _) => true
        );

        var told = default(Exception);
        try
        {
            await tls.AuthenticateAsClientAsync(
                "localhost",
                null,
                SslProtocols.Tls12,
                checkCertificateRevocation: false
            );
            // Windows judges the client's certificate once the handshake is over, so there the first read tells.
            await tls.ReadAtLeastAsync(new byte[1], 1, throwOnEndOfStream: false);
        }
        catch (Exception failed) when (failed is AuthenticationException or IOException)
        {
            told = failed;
        }

        await Assert.That(told).IsNotNull();
        await Assert
            .That(told?.GetBaseException())
            .IsNotTypeOf<SocketException>()
            .Because($"TLS is to say it: {told}");
        await Assert.That(await client.GetStream().ReadAsync(new byte[1])).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "H6: a client asked for a certificate says who it is, and logs in only with one of our own: shown $what"
    )]
    [Arguments("ours", true)]
    [Arguments("none", false)]
    [Arguments("a stranger's in the same name", false)]
    public async Task Certified(string what, bool isLetIn)
    {
        using var certificates = new Certificates();
        using var place = new RealPlace(options =>
            options with
            {
                ClientRoots = [certificates.Root],
                Listen = new IPEndPoint(IPAddress.Loopback, BothFamilies.FreePort()),
            }
        );
        using var strangers = new Certificates("Another root");
        using var shown = (isLetIn ? certificates : strangers).Issue("region-2");
        var (_, heard, _) = place.Connect(options =>
            options with
            {
                Certificate = what == "none" ? null : shown,
            }
        );
        place.Until(() => heard.Count > 0 || place.Server.Stats.TurnedAway > 0);

        await Assert
            .That(heard.Has(ReceivedKind.Up) || place.AtServer.Has(ReceivedKind.Up))
            .IsEqualTo(isLetIn);
        if (isLetIn)
            await Assert.That(place.AtServer[0].Connection.CertifiedName).IsEqualTo("region-2");
    }

    [Test]
    [DisplayName(
        "A server on one family only is found under a name that has both, without waiting for the other: $address"
    )]
    [Arguments("127.0.0.1")]
    [Arguments("::1")]
    public async Task OneFamily(string address)
    {
        using var place = new RealPlace(options =>
            options with
            {
                Listen = new IPEndPoint(IPAddress.Parse(address), BothFamilies.FreePort()),
            }
        );
        var (_, heard, _) = place.Connect();
        var took = place.Until(() => heard.Has(ReceivedKind.Up));

        await Assert.That(took.TotalMilliseconds).IsLessThan(4_000);
    }

    // The real network, but UDP may be missing, its ports are counted, and every login may be on a link of the test's own.
    sealed class UdpTap(bool hasUdp, bool hasV6 = true) : IClientNetwork
    {
        public int Open { get; private set; }
        public IPAddress? OpenedOn { get; private set; }
        public ScriptedLink? Link { get; init; }

        public IUdpPort? OpenUdp(IPAddress source, int bufferBytes)
        {
            if (!hasUdp || SystemNetwork.Instance.OpenUdp(source, bufferBytes) is not { } port)
                return null;
            Open++;
            OpenedOn = source;
            return new Tapped(this, port);
        }

        sealed class Tapped(UdpTap tap, IUdpPort port) : IUdpPort
        {
            public int Port => port.Port;

            public bool IsDead => port.IsDead;

            public bool Wait(int microseconds) => port.Wait(microseconds);

            public bool TryReceive(Span<byte> target, out int length, out NetAddress sender) =>
                port.TryReceive(target, out length, out sender);

            public SocketError Send(ReadOnlySpan<byte> run, NetAddress target) =>
                port.Send(run, target);

            public void Dispose()
            {
                tap.Open--;
                port.Dispose();
            }
        }

        public IPAddress? SourceTo(NetAddress to) =>
            hasV6 || to.IsV4 ? SystemNetwork.Instance.SourceTo(to) : null;

        public Task<Dialled> Dial(
            NetEndpoint server,
            NetClientOptions options,
            CancellationToken stop
        ) =>
            Link is { } link
                ? Task.FromResult(new Dialled(link, default, null))
                : SystemNetwork.Instance.Dial(server, options, stop);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §9.5: a client's UDP port stays with the address the device had, so that its id shows on one network only"
    )]
    public async Task OwnAddressOnly()
    {
        using var place = new RealPlace();
        var tap = new UdpTap(hasUdp: true);
        var (_, heard, connection) = place.Connect(options => options with { Network = tap });
        place.Until(() => heard.Count > 0);

        await Assert.That(connection.Stats.IsOnUdp).IsTrue();
        await Assert.That(IPAddress.IsLoopback(tap.OpenedOn ?? IPAddress.Any)).IsTrue();
    }

    // The real network, whose UDP socket says from some moment on what a test wants.
    sealed class FrailNetwork : IServerNetwork
    {
        public SocketError Says { get; set; }
        public bool FailsOnce { get; set; }

        public IUdpPort OpenUdp(NetServerOptions options, int worker) =>
            new Frail(this, SystemNetwork.Instance.OpenUdp(options, worker));

        public IAcceptor Listen(NetServerOptions options, Door door) =>
            SystemNetwork.Instance.Listen(options, door);

        sealed class Frail(FrailNetwork network, IUdpPort port) : IUdpPort
        {
            public int Port => port.Port;

            public bool IsDead => network.Says == SocketError.NotConnected;

            public bool Wait(int microseconds) => !IsDead && port.Wait(microseconds);

            public bool TryReceive(Span<byte> target, out int length, out NetAddress sender)
            {
                (length, sender) = (0, default);
                return !IsDead && port.TryReceive(target, out length, out sender);
            }

            public SocketError Send(ReadOnlySpan<byte> run, NetAddress target)
            {
                if (network.FailsOnce)
                {
                    network.FailsOnce = false;
                    throw new InvalidOperationException("boom");
                }
                return network.Says == SocketError.Success ? port.Send(run, target) : network.Says;
            }

            public void Dispose() => port.Dispose();
        }
    }

    [Test]
    [DisplayName(
        "A server whose UDP socket the system took away says so once, and whoever comes stays on TLS without waiting"
    )]
    public async Task LostSocket()
    {
        var told = new ConcurrentQueue<string>();
        var network = new FrailNetwork();
        using var place = new RealPlace(options =>
            options with
            {
                Network = network,
                Log = told.Enqueue,
            }
        );
        network.Says = SocketError.NotConnected;
        place.Step();
        var (_, heard, connection) = place.Connect();
        var took = place.Until(() => heard.Count > 0);

        await Assert.That(heard[0].Kind).IsEqualTo(ReceivedKind.Up);
        await Assert.That(connection.Stats.IsOnUdp).IsFalse();
        await Assert.That(took.TotalSeconds).IsLessThan(2.5);
        await Assert.That(told.Count(line => line.Contains("took the socket"))).IsEqualTo(1);
    }

    [Test]
    [DisplayName("What a server's system refuses to send is told within a minute, with the reason")]
    public async Task RefusedSends()
    {
        var told = new ConcurrentQueue<string>();
        var time = new BentTime();
        var network = new FrailNetwork();
        using var place = new RealPlace(options =>
            options with
            {
                Network = network,
                Log = told.Enqueue,
                Time = time,
            }
        );
        var client = place.Connect();
        var atServer = place.LogIn(client);
        network.Says = SocketError.AccessDenied;
        atServer.Append([1]);
        place.Step();
        time.Pass(seconds: 61);
        place.Until(() => told.Any(line => line.StartsWith("SendErrors")));

        await Assert
            .That(told.Single(line => line.StartsWith("SendErrors")))
            .Contains(nameof(SocketError.AccessDenied));
    }

    [Test]
    [DisplayName(
        "M7: a server that names its address of one family serves the other family on the same port: named $named"
    )]
    [Arguments("127.0.0.1")]
    [Arguments("::1")]
    public async Task NamedAddress(string named)
    {
        using var place = new RealPlace(options =>
            options with
            {
                UdpAddresses = [IPAddress.Parse(named)],
            }
        );
        var port = place.Server.LocalEndPoint.Port;
        var v4 = place.Connect(at: new NetEndpoint("127.0.0.1", port));
        var v6 = place.Connect(at: new NetEndpoint("::1", port));
        place.Until(() => v4.IsUp && v6.IsUp);

        await Assert.That(v4.Connection.Stats.IsOnUdp).IsTrue();
        await Assert.That(v6.Connection.Stats.IsOnUdp).IsTrue();
    }

    [Test]
    [DisplayName("S3: a client that can open no UDP port at all plays over TLS, without waiting")]
    public async Task WithoutUdp()
    {
        using var place = new RealPlace();
        var (_, heard, connection) = place.Connect(options =>
            options with
            {
                Network = new UdpTap(hasUdp: false),
            }
        );
        var took = place.Until(() => heard.Count > 0);

        await Assert.That(heard[0].Kind).IsEqualTo(ReceivedKind.Up);
        await Assert.That(connection.Stats.IsOnUdp).IsFalse();
        await Assert.That(took.TotalSeconds).IsLessThan(2.5);
    }

    [Test]
    [DisplayName("E: a connection to nobody is Down once when we close it")]
    public async Task NobodyThere()
    {
        using var place = new RealPlace();
        using var probe = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Stream,
            ProtocolType.Tcp
        );
        probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = (
            (IPEndPoint)(probe.LocalEndPoint ?? throw new InvalidOperationException())
        ).Port;
        var (_, heard, connection) = place.Connect(at: new NetEndpoint("127.0.0.1", port));
        for (var i = 0; i < 50; i++)
            place.Step();
        var before = heard.Count;
        connection.Close(3, CloseMode.Drain);
        place.Until(() => heard.Count > 0);
        for (var i = 0; i < 50; i++)
            place.Step();

        await Assert.That(before).IsEqualTo(0);
        await Assert.That(heard.Count).IsEqualTo(1);
        await Assert.That((heard[0].Cause, heard[0].Reason)).IsEqualTo((DownCause.Local, 3U));
    }

    [Test]
    [DisplayName(
        "Drain: every client reads the reason, nobody else gets in, and the server knows when all are gone"
    )]
    public async Task DrainsAll()
    {
        using var place = new RealPlace(options => options with { Workers = 2, UdpPorts = [0, 0] });
        place.OnServer = one =>
        {
            if (one.Kind == ReceivedKind.Up)
                one.Connection.Admit();
        };
        for (var i = 0; i < 12; i++)
            place.Connect();
        place.Until(() =>
            place.Clients.TrueForAll(one => one.Heard.Has(ReceivedKind.Up))
            && place.AtServer.Count(ReceivedKind.Up) == 12
        );
        foreach (var one in place.AtServer.ToList())
            one.Connection.Append(new byte[50_000]);
        place.Server.BeginDrain(99, TimeSpan.FromSeconds(20));
        var (_, late, _) = place.Connect();
        place.Until(() => place.Server.IsDrained);
        place.Until(() => place.Clients.Take(12).All(one => one.Heard.Has(ReceivedKind.Down)));

        await Assert
            .That(
                place
                    .Clients.Take(12)
                    .All(one =>
                        one.Heard[^1].Reason == 99 && one.Heard.Count(ReceivedKind.Message) == 1
                    )
            )
            .IsTrue();
        await Assert.That(late.Has(ReceivedKind.Up)).IsFalse();
        await Assert.That(place.Server.IsAccepting).IsFalse();
        await Assert.That(place.AtServer.Count(ReceivedKind.Down)).IsEqualTo(12);
    }

    [Test]
    [DisplayName(
        "An address that swallows everything costs a quarter of a second, not a timeout, and a few seconds when the other's server is only just back: $isRestarting, over a WebSocket too: $isWebSocket"
    )]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task SwallowedAddress(bool isWebSocket, bool isRestarting)
    {
        using var good = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Stream,
            ProtocolType.Tcp
        );
        var port = BothFamilies.FreePort();
        good.Bind(new IPEndPoint(IPAddress.Loopback, port));
        using var swallowing = new SwallowingAddress(port);
        if (!isRestarting)
            good.Listen(5);
        var options = new NetClientOptions { Lookup = BothFamilies.Find };
        using var client = new NetClient(
            isWebSocket
                ? WebSocketClient.Over(options, new Uri($"ws://localhost:{port}/game"))
                : options
        );
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        client.Connect(new NetEndpoint("localhost", port), []);
        if (isRestarting)
        {
            await Task.Delay(1_000);
            good.Listen(5);
        }
        var isAsked = good.Poll(8_000_000, SelectMode.SelectRead);
        var took = System.Diagnostics.Stopwatch.GetElapsedTime(began);

        await Assert.That(isAsked).IsTrue();
        await Assert.That(took.TotalMilliseconds).IsBetween(200, isRestarting ? 8_000 : 4_000);
    }

    [Test]
    [DisplayName(
        "An address that refused, or hung up ($hangsUp), is asked again while another that answers nobody is still waited for, over a WebSocket: $isWebSocket"
    )]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task AskedAgain(bool hangsUp, bool isWebSocket)
    {
        using var good = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Stream,
            ProtocolType.Tcp
        );
        var port = BothFamilies.FreePort();
        good.Bind(new IPEndPoint(IPAddress.Loopback, port));
        using var swallowing = new SwallowingAddress(port);
        // The wait of one round never ends, nor what is left of it.
        var time = new BentTime(wait =>
            wait <= DialRounds.FirstPatience && wait.TotalSeconds > 2.5
                ? Timeout.InfiniteTimeSpan
                : wait
        );
        var options = new NetClientOptions { Time = time, Lookup = BothFamilies.Find };
        using var client = new NetClient(
            isWebSocket
                ? WebSocketClient.Over(options, new Uri($"ws://localhost:{port}/game"))
                : options
        );
        if (hangsUp)
            good.Listen(5);
        client.Connect(new NetEndpoint("localhost", port), []);
        var began = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(began).TotalSeconds < 1)
            if (hangsUp && good.Poll(10_000, SelectMode.SelectRead))
                (await good.AcceptAsync()).Dispose();
            else
                await Task.Delay(10);
        if (!hangsUp)
            good.Listen(5);
        var isAsked = good.Poll(5_000_000, SelectMode.SelectRead);

        await Assert.That(isAsked).IsTrue();
    }

    [Test]
    [DisplayName(
        "E: a client that connects while another thread disposes it is told that it is over, one way or the other"
    )]
    public async Task ConnectsWhileDisposed()
    {
        var untold = 0;
        for (var round = 0; round < 300; round++)
        {
            var client = new NetClient(new NetClientOptions());
            using var start = new Barrier(2);
            var delay = round;
            var disposer = new Thread(() =>
            {
                start.SignalAndWait();
                Thread.SpinWait(delay);
                client.Dispose();
            });
            disposer.Start();
            start.SignalAndWait();
            var isConnecting = true;
            try
            {
                client.Connect(new NetEndpoint("127.0.0.1", 9), []);
            }
            catch (ObjectDisposedException)
            {
                isConnecting = false;
            }
            disposer.Join();
            while (client.TryReceive(out var received))
                isConnecting &= received.Kind != ReceivedKind.Down;
            untold += isConnecting ? 1 : 0;
        }

        await Assert.That(untold).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "Whoever disposes a server wakes the loop that sleeps, and a drain under way is over: $isDraining"
    )]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisposedAsleep(bool isDraining)
    {
        using var place = new RealPlace();
        var server = place.Server;
        if (isDraining)
            server.BeginDrain(1, TimeSpan.FromSeconds(1));
        while (server.TryReceive(out _)) { }
        var sleeper = new Thread(() => server.Park(Timeout.InfiniteTimeSpan))
        {
            IsBackground = true,
        };
        sleeper.Start();
        while (!sleeper.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin))
            Thread.Yield();
        server.Dispose();
        var isAwake = sleeper.Join(5_000);

        await Assert.That(isAwake).IsTrue();
        await Assert.That(server.IsDrained).IsEqualTo(isDraining);
    }

    [Test]
    [DisplayName("The loop does not sleep beside messages it has not taken yet")]
    public async Task ParksBesideMessages()
    {
        using var place = new RealPlace(options => options with { UdpPorts = [] });
        var guest = place.Connect();
        var (client, _, connection) = guest;
        place.LogIn(guest);
        while (place.Server.TryReceive(out _)) { }
        for (var i = 0; i < 5; i++)
            connection.Append([1]);
        client.Flush();
        for (var i = 0; i < 100; i++)
        {
            client.Pump();
            place.Server.PumpWorker(0);
            Thread.Sleep(1);
        }
        var isFirst = place.Server.TryReceive(out _);
        var began = Stopwatch.GetTimestamp();
        place.Server.Park(TimeSpan.FromSeconds(3));
        var took = Stopwatch.GetElapsedTime(began);
        var left = 0;
        while (place.Server.TryReceive(out _))
            left++;

        await Assert.That(isFirst).IsTrue();
        await Assert.That(left).IsEqualTo(4);
        await Assert.That(took.TotalSeconds).IsLessThan(2);
    }

    [Test]
    [DisplayName(
        "A loop asleep in Park hears of a drain that another thread begins, and may sleep again after it was interrupted: $isInterrupted"
    )]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WokenByAnother(bool isInterrupted)
    {
        using var place = new RealPlace(options => options with { UdpPorts = [] });
        var server = place.Server;
        var thrown = default(Exception);
        var sleeper = new Thread(() =>
        {
            try
            {
                server.Park(Timeout.InfiniteTimeSpan);
            }
            catch (ThreadInterruptedException) { }
            if (!isInterrupted)
                return;
            try
            {
                server.Park(RealPlace.Blink);
            }
            catch (InvalidOperationException stuck)
            {
                thrown = stuck;
            }
        })
        {
            IsBackground = true,
        };
        sleeper.Start();
        while (!sleeper.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin))
            Thread.Yield();
        if (isInterrupted)
            sleeper.Interrupt();
        else
            server.BeginDrain(1, TimeSpan.FromSeconds(1));
        var isAwake = sleeper.Join(5_000);

        await Assert.That(isAwake).IsTrue();
        await Assert.That(thrown).IsNull();
    }

    [Test]
    [DisplayName(
        "A client without a UDP socket sleeps until its next timer, and is woken by $what"
    )]
    [Arguments("a message")]
    [Arguments("a close")]
    [Arguments("a dispose")]
    [Arguments("another network")]
    [Arguments("another login")]
    [Arguments("bytes on its link")]
    [Arguments("a write that is over")]
    public async Task AsleepOnTls(string what)
    {
        var link = new ScriptedLink { TakesBytes = false };
        using var client = new NetClient(
            new NetClientOptions
            {
                // It stands still, so the first timer goes off after two seconds.
                Time = new Hands(),
                Network = new UdpTap(hasUdp: false) { Link = link },
            }
        );
        var connection = client.Connect(new NetEndpoint("localhost", 1), []);
        while (client.Pump()) { }
        var sleeper = new Thread(() => client.Park(Timeout.InfiniteTimeSpan))
        {
            IsBackground = true,
        };
        sleeper.Start();
        var isAsleep = !sleeper.Join(200);
        switch (what)
        {
            case "a message":
                connection.Append([1]);
                client.Flush();
                break;
            case "a close":
                connection.Close(1, CloseMode.Abort);
                break;
            case "a dispose":
                client.Dispose();
                break;
            case "another network":
                client.OnNetworkChanged();
                break;
            case "another login":
                client.Connect(new NetEndpoint("localhost", 1), []);
                break;
            case "bytes on its link":
                link.Say([0]);
                break;
            default:
                link.FinishWriting();
                break;
        }
        var isAwake = sleeper.Join(1_500);
        var hasMoved = client.Pump();

        await Assert.That(isAsleep).IsTrue();
        await Assert.That(isAwake).IsTrue();
        await Assert.That(hasMoved).IsEqualTo(what != "a dispose");
        await Assert.That(client.IsDrained).IsEqualTo(what is "a close" or "a dispose");
    }

    [Test]
    [DisplayName(
        "S9: a Welcome's keys are gone from the bytes a client's link was read into once they are read"
    )]
    public async Task WipesWhatItRead()
    {
        var link = new ScriptedLink();
        using var client = new NetClient(
            new NetClientOptions { Network = new UdpTap(hasUdp: false) { Link = link } }
        );
        client.Connect(new NetEndpoint("localhost", 1), []);
        link.Say(
            Prologue.Write(
                Prologue.Version,
                65_536,
                15 * Micros.Second,
                udpPort: 1,
                new PathId[HeldIds.Limit],
                bytes => bytes.Fill(0xAB),
                out _
            )
        );
        SpinWait.SpinUntil(
            () =>
            {
                client.Pump();
                return link.Reads == 2;
            },
            TimeSpan.FromSeconds(10)
        );

        await Assert.That(link.Reads).IsEqualTo(2);
        await Assert.That(link.ReadsInto.Span.Contains((byte)0xAB)).IsFalse();
    }

    [Test]
    [DisplayName(
        "Threads that sleep until they are woken are woken for a login and for each message"
    )]
    public async Task Sleepers()
    {
        var sleep = TimeSpan.FromSeconds(20);
        using var server = new NetServer(
            new NetServerOptions { Listen = new IPEndPoint(IPAddress.IPv6Any, 0) }
        );
        using var client = new NetClient(new NetClientOptions());
        var isOver = false;
        var worker = Loop(() => server.PumpWorker(0), () => server.ParkWorker(0, sleep));
        var pump = Loop(client.Pump, () => client.Park(sleep));

        var connection = client.Connect(
            new NetEndpoint("localhost", server.LocalEndPoint.Port),
            []
        );
        var started = Stopwatch.GetTimestamp();
        // Timers wake a worker every second, so a lost ring shows only over many messages.
        for (var returned = 0; returned < 40 && Stopwatch.GetElapsedTime(started) < sleep; )
        {
            server.Park(RealPlace.Blink);
            while (server.TryReceive(out var received))
                if (received.Kind == ReceivedKind.Message)
                    received.Connection.Append(received.Bytes);
            server.Flush();
            while (client.TryReceive(out var received))
            {
                if (received.Kind == ReceivedKind.Message)
                    returned++;
                connection.Append([1]);
            }
            client.Flush();
        }
        var took = Stopwatch.GetElapsedTime(started);
        Volatile.Write(ref isOver, true);
        server.Dispose();
        client.Dispose();
        worker.Join();
        pump.Join();

        await Assert.That(took).IsLessThan(sleep * 0.75);

        Thread Loop(Func<bool> run, Action wait)
        {
            var thread = new Thread(() =>
            {
                while (!Volatile.Read(ref isOver))
                    if (!run())
                        wait();
            });
            thread.Start();
            return thread;
        }
    }

    [Test]
    [DisplayName("An address that takes the connection but not TLS leaves the others their turn")]
    public async Task WrongAddress()
    {
        using var place = new RealPlace(options =>
            options with
            {
                Listen = new IPEndPoint(IPAddress.Loopback, BothFamilies.FreePort()),
                UdpPorts = [],
            }
        );
        using var wrong = new Site(
            IPAddress.IPv6Loopback,
            answer: "",
            place.Server.LocalEndPoint.Port
        );
        var (_, heard, _) = place.Connect();
        var took = place.Until(() => heard.Count > 0);

        await Assert.That(heard[0].Kind).IsEqualTo(ReceivedKind.Up);
        await Assert.That(took.TotalSeconds).IsLessThan(3);
    }

    [Test]
    [DisplayName(
        "A client hears of a certificate that is wrong though the server's other address does not answer: at once where there is no way to that one, has one $hasV6"
    )]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WrongCertificateOnOneFamily(bool hasV6)
    {
        var time = new Hands();
        using var others = new Certificates("Another root");
        using var place = new RealPlace(options =>
            options with
            {
                Listen = new IPEndPoint(IPAddress.Loopback, BothFamilies.FreePort()),
                UdpPorts = [],
            }
        );
        var (_, heard, _) = place.Connect(
            options =>
                options with
                {
                    Roots = [others.Root],
                    Network = new UdpTap(hasUdp: true, hasV6),
                    Time = time,
                    Log = _ => time.Pass(hasV6 ? 5 : 0),
                },
            new NetEndpoint("game.localhost", place.Server.LocalEndPoint.Port)
        );
        var took = place.Until(() => heard.Count > 0);

        await Assert.That(heard[0].Cause).IsEqualTo(DownCause.Fault);
        await Assert.That(took.TotalSeconds).IsLessThan(5);
    }

    [Test]
    [DisplayName(
        "A server slow to speak TLS is reached all the same, though its other address refuses"
    )]
    public async Task SlowTls()
    {
        using var place = new RealPlace(options =>
            options with
            {
                Listen = new IPEndPoint(IPAddress.Loopback, BothFamilies.FreePort()),
                UdpPorts = [],
            }
        );
        using var relay = new Relay(place.Server.LocalEndPoint, BothFamilies.FreePort());
        var (_, heard, _) = place.Connect(
            options => options with { Time = BentTime.Without(DialRounds.SilentAfter) },
            new NetEndpoint("localhost", relay.Port)
        );
        place.Until(() => heard.Count > 0);

        await Assert.That(heard[0].Kind).IsEqualTo(ReceivedKind.Up);
    }

    [Test]
    [DisplayName(
        "While one address keeps its silence, the other is asked until the server behind it is back"
    )]
    public async Task OtherIsBack()
    {
        using var place = new RealPlace(options =>
            options with
            {
                Listen = new IPEndPoint(IPAddress.Loopback, BothFamilies.FreePort()),
                UdpPorts = [],
            }
        );
        var port = BothFamilies.FreePort();
        using var silent = new TcpListener(IPAddress.IPv6Loopback, port);
        silent.Start();
        var said = 0;
        var (_, heard, _) = place.Connect(
            options =>
                options with
                {
                    Time = BentTime.Without(DialRounds.SilentAfter),
                    Log = _ => Interlocked.Increment(ref said),
                },
            new NetEndpoint("localhost", port)
        );
        place.Until(() => Volatile.Read(ref said) >= 2);
        using var relay = new Relay(place.Server.LocalEndPoint, port);
        var took = place.Until(() => heard.Count > 0);

        await Assert.That(heard[0].Kind).IsEqualTo(ReceivedKind.Up);
        await Assert.That(took.TotalSeconds).IsLessThan(5);
    }

    [Test]
    [DisplayName(
        "A server that is full at first is asked again, though the name's last address $what"
    )]
    [Arguments("takes the connection and says nothing", false)]
    [Arguments("has somebody else's certificate", true)]
    public async Task FullAtFirst(string what, bool isStranger)
    {
        using var ours = new Certificates();
        using var others = new Certificates("Another root");
        using var right = ours.Issue("game.localhost");
        using var wrong = others.Issue("game.localhost");
        using var place = new RealPlace(options =>
            options with
            {
                UdpPorts = [],
                Certificate = right,
            }
        );
        // Windows connects to no wildcard address.
        using var relay = new Relay(
            new IPEndPoint(IPAddress.IPv6Loopback, place.Server.LocalEndPoint.Port),
            BothFamilies.FreePort(),
            isV6: true,
            hangsUpOn: 1
        );
        var last = new IPEndPoint(IPAddress.Loopback, relay.Port);
        using var silent = isStranger ? null : new TcpListener(last);
        silent?.Start();
        using var stranger = !isStranger
            ? null
            : new RealPlace(options =>
                options with
                {
                    Listen = last,
                    UdpPorts = [],
                    Certificate = wrong,
                }
            );
        var (_, heard, _) = place.Connect(
            options =>
                options with
                {
                    Roots = [ours.Root],
                    Time = isStranger
                        ? TimeProvider.System
                        : BentTime.Without(DialRounds.SilentAfter),
                },
            new NetEndpoint("game.localhost", relay.Port)
        );
        place.Until(() => heard.Count > 0);

        await Assert.That(heard[0].Kind).IsEqualTo(ReceivedKind.Up);
    }

    // Leads to the server, a little later than asked, once it has hung up on the first few.
    sealed class Relay : IDisposable
    {
        readonly TcpListener near;
        readonly IPEndPoint server;
        int left;

        public Relay(IPEndPoint server, int port, bool isV6 = false, int hangsUpOn = 0)
        {
            this.server = server;
            left = hangsUpOn;
            near = new TcpListener(isV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, port);
            near.Start();
            _ = TakeAll();
        }

        public int Port => (near.LocalEndpoint as IPEndPoint)?.Port ?? 0;

        async Task TakeAll()
        {
            try
            {
                while (true)
                    _ = Pass(await near.AcceptTcpClientAsync());
            }
            catch (Exception over) when (over is SocketException or ObjectDisposedException) { }
        }

        async Task Pass(TcpClient taken)
        {
            using var client = taken;
            if (left-- > 0)
                return;
            await Task.Delay(100);
            using var far = new TcpClient();
            await far.ConnectAsync(server);
            await Task.WhenAny(
                client.GetStream().CopyToAsync(far.GetStream()),
                far.GetStream().CopyToAsync(client.GetStream())
            );
        }

        public void Dispose() => near.Dispose();
    }

    [Test]
    [DisplayName(
        "One thread may append while another receives, as long as they take turns, for which they wait"
    )]
    public async Task TakesTurns()
    {
        const int messages = 5_000;
        using var place = new RealPlace(options => options with { UdpPorts = [] });
        using var client = new NetClient(new NetClientOptions());
        Connection connection;
        using (client.TakeLoop())
            connection = client.Connect(place.At, []);
        var received = new List<int>();
        var isOver = false;
        var pump = new Thread(() =>
        {
            while (!Volatile.Read(ref isOver))
            {
                client.Pump();
                place.Server.PumpWorker(0);
            }
        });
        var sender = new Thread(() =>
        {
            for (var i = 0; i < messages; i++)
            {
                using var turn = client.TakeLoop();
                connection.Append(BitConverter.GetBytes(i));
                client.Flush();
            }
        });
        pump.Start();
        sender.Start();
        for (
            var began = Stopwatch.GetTimestamp();
            received.Count < messages && Stopwatch.GetElapsedTime(began).TotalSeconds < 20;

        )
        {
            using (client.TakeLoop())
                while (client.TryReceive(out _)) { }
            while (place.Server.TryReceive(out var one))
                if (one.Kind == ReceivedKind.Message)
                    received.Add(BitConverter.ToInt32(one.Bytes));
        }
        sender.Join();
        Volatile.Write(ref isOver, true);
        pump.Join();
        bool isRefusedTwice;
        using (client.TakeLoop())
            isRefusedTwice = IsRefused();
        client.Flush();
        var isRefusedBesideOne = false;
        var late = new Thread(() => isRefusedBesideOne = IsRefused());
        late.Start();
        late.Join();

        await Assert.That(received.SequenceEqual(Enumerable.Range(0, messages))).IsTrue();
        await Assert.That(isRefusedTwice).IsTrue();
        await Assert.That(isRefusedBesideOne).IsTrue();

        bool IsRefused()
        {
            try
            {
                client.TakeLoop().Dispose();
                return false;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    [Test]
    [DisplayName("A fault while serving one login ends that one, and the others go on")]
    public async Task FaultStaysAlone()
    {
        var faults = new List<Exception>();
        using var place = new RealPlace(options =>
            options with
            {
                Judge = hello =>
                    hello.BuildId == "bomb" ? throw new InvalidOperationException("boom") : null,
                Faulted = faults.Add,
            }
        );
        var (_, before, _) = place.Connect();
        place.Until(() => before.Has(ReceivedKind.Up));
        var (_, bomb, _) = place.Connect(options => options with { BuildId = "bomb" });
        place.Until(() => bomb.Has(ReceivedKind.Down));
        var (_, after, connection) = place.Connect();
        place.Until(() => after.Has(ReceivedKind.Up));
        connection.Append([1]);
        place.Until(() => place.AtServer.Has(ReceivedKind.Message));

        await Assert.That(faults.Single().Message).IsEqualTo("boom");
        await Assert.That(place.Server.Stats.Faults).IsEqualTo(1);
        await Assert.That(place.Server.Stats.Connections).IsEqualTo(2);
        await Assert.That(before.Has(ReceivedKind.Down)).IsFalse();
    }

    [Test]
    [DisplayName(
        "A client on TLS that pumps once a frame gets all that has come, not one read's worth a frame"
    )]
    public async Task KeepsUp()
    {
        const int messages = 60;
        using var place = new RealPlace(options => options with { UdpPorts = [] });
        var client = place.Connect();
        var atServer = place.LogIn(client);
        for (var i = 0; i < messages; i++)
            atServer.Append(new byte[2_000]);
        place.Server.Flush();
        for (var i = 0; i < 50; i++)
            if (!place.Server.PumpWorker(0))
                place.Server.ParkWorker(0, RealPlace.Blink);
        var (frames, got) = (0, 0);
        for (; got < messages && frames < 100; frames++)
        {
            client.Client.Park(5 * RealPlace.Blink);
            client.Client.Pump();
            while (client.Client.TryReceive(out var received))
                got += received.Kind == ReceivedKind.Message ? 1 : 0;
        }

        await Assert.That(got).IsEqualTo(messages);
        await Assert.That(frames).IsLessThanOrEqualTo(4);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §11.1: a client on UDP hears at once of a fault that ended its session at the server"
    )]
    public async Task TellsItsFault()
    {
        var network = new FrailNetwork();
        using var place = new RealPlace(options => options with { Network = network });
        var client = place.Connect();
        var atServer = place.LogIn(client);
        network.FailsOnce = true;
        atServer.Append([1]);
        place.Until(() => client.IsDown);

        await Assert.That(client.Heard[^1].Cause).IsEqualTo(DownCause.Fault);
        await Assert.That(client.Heard[^1].Reason).IsEqualTo(NetReason.Fault);
        await Assert.That(place.AtServer[^1].Reason).IsEqualTo(NetReason.Fault);
        await Assert.That(client.Heard[^1].History).Contains("the other side");
        await Assert.That(client.Heard[^1].History).Contains("INTERNAL_ERROR (0x01)");
        await Assert.That(place.AtServer[^1].History).Contains("this side");
    }

    [Test]
    [DisplayName(
        "H5: when the loop reads nothing and the shared limit is passed, whoever has not logged in is closed first, then whoever has sent most"
    )]
    public async Task Hoarder()
    {
        using var place = new RealPlace(options =>
            options with
            {
                MaxConnections = 10,
                ReceivedBytes = 1 << 17,
                ReceivedMessages = 4,
                ReceiveMemory = 310_000,
            }
        );
        var (_, modest, little) = place.Connect();
        var (_, greedy, much) = place.Connect();
        place.Until(() =>
            modest.Has(ReceivedKind.Up)
            && greedy.Has(ReceivedKind.Up)
            && place.AtServer.Count(ReceivedKind.Up) == 2
        );
        foreach (var one in place.AtServer.ToList())
            one.Connection.Admit();
        var (_, unknown, some) = place.Connect();
        place.Until(() =>
            unknown.Has(ReceivedKind.Up) && place.AtServer.Count(ReceivedKind.Up) == 3
        );
        for (var i = 0; i < 60; i++)
            much.Append(new byte[4_000]);
        for (var i = 0; i < 25; i++)
            little.Append(new byte[4_000]);
        for (var i = 0; i < 25; i++)
            some.Append(new byte[4_000]);
        place.Receives = false;
        place.Until(() => greedy.Has(ReceivedKind.Down), seconds: 5);
        // Long enough for the next one to go, if one were not enough.
        for (var i = 0; i < 200; i++)
            place.Step();

        await Assert.That(unknown.Has(ReceivedKind.Down)).IsTrue();
        await Assert.That(greedy.Has(ReceivedKind.Down)).IsTrue();
        await Assert.That(greedy[^1].Reason).IsEqualTo(NetReason.Overflow);
        await Assert.That(modest.Has(ReceivedKind.Down)).IsFalse();
    }

    [Test]
    [DisplayName("Setting $setting to something that cannot work is refused by name")]
    [Arguments("UdpPorts")]
    [Arguments("PublishedUdpPorts")]
    [Arguments("SendMemory")]
    [Arguments("ReceiveMemory")]
    [Arguments("AfterLogin")]
    [Arguments("BeforeLogin")]
    [Arguments("ReceivedBytes")]
    [Arguments("NotLoggedIn")]
    [Arguments("Certificate")]
    [Arguments("UdpAddresses")]
    [Arguments("SilenceLimit")]
    [Arguments("ResetKey")]
    public async Task Validates(string setting)
    {
        using var certificates = new Certificates();
        using var expired = certificates.Issue("localhost", validForDays: -1);
        var options = new NetServerOptions { Listen = new IPEndPoint(IPAddress.Loopback, 0) };
        options.Validate();
        var wrong = setting switch
        {
            "UdpPorts" => options with { UdpPorts = [1, 2] },
            "PublishedUdpPorts" => options with
            {
                Workers = 2,
                UdpPorts = [1, 2],
                PublishedUdpPorts = [7, 7],
            },
            "SendMemory" => options with { SendMemory = 60L << 20 },
            "ReceiveMemory" => options with { ReceiveMemory = 20L << 20 },
            "NotLoggedIn" => options with { NotLoggedIn = default },
            "AfterLogin" => options with
            {
                AfterLogin = new NetLimits(16 << 10, 8 << 10, 100 << 10),
            },
            "BeforeLogin" => options with { BeforeLogin = new NetLimits(1_000, 8_000, 100_000) },
            "ReceivedBytes" => options with { ReceivedBytes = 65_536 },
            "UdpAddresses" => options with { UdpAddresses = [IPAddress.Any, IPAddress.Loopback] },
            "SilenceLimit" => options with { SilenceLimit = TimeSpan.FromSeconds(9.9) },
            "ResetKey" => options with { ResetKey = new byte[31] },
            _ => options with { Certificate = expired },
        };

        await Assert
            .That(wrong.Validate)
            .Throws<ArgumentException>()
            .WithMessageContaining(setting);
    }

    [Test]
    [DisplayName(
        "What a server may hold grows with its connections, its workers and its largest message unless it is set"
    )]
    public async Task HoldsEnough()
    {
        var options = new NetServerOptions { Listen = new IPEndPoint(IPAddress.Loopback, 0) };
        var many = options with { MaxConnections = 200_000 };
        var large = options with
        {
            Workers = 40,
            AfterLogin = new NetLimits(8 << 20, 5 << 20, 16 << 20),
        };

        await Assert.That(many.Validate).ThrowsNothing();
        await Assert.That(large.Validate).ThrowsNothing();
        await Assert.That(large.ReceivedBytes).IsEqualTo(16 << 20);
    }
}
