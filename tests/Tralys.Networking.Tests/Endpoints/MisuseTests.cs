using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Tralys.Networking.Tests.Simulated;
using Tralys.Networking.WebSockets;

namespace Tralys.Networking.Tests.Endpoints;

[ParallelGroup(RealTime.Group)]
public class MisuseTests
{
    [Test]
    [DisplayName(
        "A server refuses to flush a connection of somebody else's, and its own still get what was appended"
    )]
    public async Task FlushesNobodyElses()
    {
        using var place = new SimPlace(1) { FlushesAll = false };
        var client = place.Connect();
        var atServer = place.LogIn(client);
        atServer.Append([1]);
        client.Connection.Append([2]);
        var refused = Assert.Throws<ArgumentException>(() =>
            place.Server.Flush([client.Connection])
        );
        place.Server.Flush();
        place.Until(() => client.Heard.Has(ReceivedKind.Message));

        await Assert.That(refused.ParamName).IsEqualTo("connections");
    }

    [Test]
    [DisplayName(
        "Once it is disposed a client says so, and its thread neither spins nor sleeps for ever"
    )]
    public async Task EndsItsThread()
    {
        var client = new NetClient(new NetClientOptions());
        var wasDisposed = client.IsDisposed;
        client.Dispose();
        var took = default(TimeSpan);
        var thread = new Thread(() =>
        {
            var began = Stopwatch.GetTimestamp();
            client.Park(Timeout.InfiniteTimeSpan);
            took = Stopwatch.GetElapsedTime(began);
        })
        {
            IsBackground = true,
        };
        thread.Start();
        var isBack = thread.Join(5_000);

        await Assert.That(wasDisposed).IsFalse();
        await Assert.That(client.IsDisposed).IsTrue();
        await Assert.That(isBack).IsTrue();
        await Assert.That(took.TotalMilliseconds).IsGreaterThan(30);
    }

    [Test]
    [DisplayName("A thread that pumps a worker while another is parked on it is told")]
    public async Task OneThreadEach()
    {
        // The clock stands still and there is no socket, so nothing wakes the first one.
        using var server = new NetServer(
            new NetServerOptions
            {
                Listen = new IPEndPoint(IPAddress.Loopback, 0),
                Time = new Hands(),
            }
        );
        while (server.PumpWorker(0)) { }
        var parked = new Thread(() => server.ParkWorker(0, Timeout.InfiniteTimeSpan))
        {
            IsBackground = true,
        };
        parked.Start();
        while (!parked.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin))
            Thread.Yield();

        await Assert
            .That(() => server.PumpWorker(0))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("two threads");
    }

    [Test]
    [DisplayName("Null is refused by name wherever there has to be something")]
    public async Task NamesNulls()
    {
        var server = new NetServerOptions { Listen = new IPEndPoint(IPAddress.Loopback, 0) };
        var client = new NetClientOptions();
        var listener = new WebSocketListenerOptions { Listen = server.Listen, Path = "/" };
        using var running = new NetServer(server);
        (string Setting, Action Use)[] uses =
        [
            ("Listen", (server with { Listen = Null<IPEndPoint>() }).Validate),
            ("UdpPorts", (server with { UdpPorts = Null<ushort[]>() }).Validate),
            ("UdpAddresses", (server with { UdpAddresses = Null<IPAddress[]>() }).Validate),
            ("UdpAddresses", (server with { UdpAddresses = [Null<IPAddress>()] }).Validate),
            ("Fingerprints", (server with { Fingerprints = Null<ulong[]>() }).Validate),
            ("Time", (server with { Time = Null<TimeProvider>() }).Validate),
            ("Roots", (client with { Roots = Null<X509Certificate2Collection>() }).Validate),
            ("BuildId", (client with { BuildId = Null<string>() }).Validate),
            ("Fingerprints", (client with { Fingerprints = Null<ulong[]>() }).Validate),
            ("Time", (client with { Time = Null<TimeProvider>() }).Validate),
            ("Listen", () => Open(listener with { Listen = Null<IPEndPoint>() })),
            ("Path", () => Open(listener with { Path = Null<string>() })),
            ("AllowedOrigins", () => Open(listener with { AllowedOrigins = Null<string[]>() })),
        ];
        var refused = uses.Select(one => Refused(one.Use));

        await Assert
            .That(string.Join(' ', refused))
            .IsEqualTo(string.Join(' ', uses.Select(one => one.Setting)));

        void Open(WebSocketListenerOptions options) =>
            new WebSocketListener(running, options).Dispose();

        static T Null<T>() => (new T[1])[0];

        static string Refused(Action use)
        {
            try
            {
                use();
                return "nothing";
            }
            catch (ArgumentException refusal)
            {
                return refusal.ParamName ?? "";
            }
            catch (NullReferenceException)
            {
                return "no name";
            }
        }
    }

    [Test]
    [DisplayName(
        "With the least memory that is accepted a client may fill its window and be sent a full queue, beside others who hold a little: $carrier"
    )]
    [Arguments("UDP")]
    [Arguments("TLS")]
    public async Task LeastMemory(string carrier)
    {
        const int size = 1_707;
        using var place = new SimPlace(
            1,
            options =>
                AtLeast(
                    options with
                    {
                        UdpPorts = carrier == "UDP" ? [0] : [],
                        MaxConnections = 3,
                        ReceivedMessages = 2,
                        ReceivedBytes = 1 << 17,
                        AfterLogin = new NetLimits(100_000, 65_536, 150_000),
                    }
                )
        );
        var clients = Enumerable.Range(0, 3).Select(_ => place.Connect()).ToList();
        place.Until(() => place.AtServer.Count(ReceivedKind.Up) == 3);
        var atServer = place.AtServer.ConvertAll(one => one.Connection);
        foreach (var one in atServer)
        {
            one.Admit();
            one.Append(new byte[size]);
        }
        place.Until(() => clients.TrueForAll(one => one.Heard.Has(ReceivedKind.Message)));
        place.Pass(TimeSpan.FromSeconds(1));
        place.Receives = false;
        for (var i = 0; i < 100; i++)
            clients[0].Connection.Append(new byte[size]);
        place.Pass(TimeSpan.FromSeconds(3));
        foreach (var client in clients.Skip(1))
            client.Connection.Append(new byte[size]);
        place.Pass(TimeSpan.FromSeconds(3));
        var isFull = true;
        while (isFull && atServer[0].Stats.Unacknowledged + size + 2 <= 150_000)
            isFull = atServer[0].Append(new byte[size]);
        place.Receives = true;
        place.Pass(TimeSpan.FromSeconds(3));

        await Assert.That(isFull).IsTrue();
        await Assert.That(clients.Exists(one => one.IsDown)).IsFalse();
        await Assert.That(place.AtServer.Count(ReceivedKind.Message)).IsEqualTo(102);
    }

    static NetServerOptions AtLeast(NetServerOptions options)
    {
        var send = Least(bytes => options with { SendMemory = bytes });
        var receive = Least(bytes => options with { ReceiveMemory = bytes });
        return options with { SendMemory = send, ReceiveMemory = receive };

        static long Least(Func<long, NetServerOptions> with)
        {
            var (refused, accepted) = (0L, 1L << 30);
            while (accepted - refused > 1)
            {
                var bytes = (refused + accepted) / 2;
                try
                {
                    with(bytes).Validate();
                    accepted = bytes;
                }
                catch (ArgumentException)
                {
                    refused = bytes;
                }
            }
            return accepted;
        }
    }
}
