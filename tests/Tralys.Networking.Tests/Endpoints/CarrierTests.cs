using System.Net;
using Tralys.Networking.Testing;
using Tralys.Networking.WebSockets;

namespace Tralys.Networking.Tests.Endpoints;

public enum Carrier
{
    Udp,
    Tls,
    WebSocket,
}

// What every carrier promises, on real sockets.
[ParallelGroup(RealTime.Group)]
public class CarrierTests
{
    static readonly Carrier[] carriers = Enum.GetValues<Carrier>();

    public static IEnumerable<Carrier> Carriers() => carriers;

    sealed class Session : IDisposable
    {
        readonly WebSocketListener? listener;
        readonly Guest guest;

        public Session(
            Carrier carrier,
            Func<NetServerOptions, NetServerOptions>? change = null,
            BadNetwork? bad = null
        )
        {
            Place = new RealPlace(options =>
            {
                options = options with { UdpPorts = carrier == Carrier.Udp ? [0] : [] };
                return change?.Invoke(options) ?? options;
            });
            if (carrier == Carrier.WebSocket)
            {
                listener = new WebSocketListener(
                    Place.Server,
                    new WebSocketListenerOptions
                    {
                        Listen = new IPEndPoint(IPAddress.Loopback, 0),
                        Path = "/",
                    }
                );
                var uri = new Uri($"ws://127.0.0.1:{listener.LocalEndPoint.Port}/");
                guest = Place.Connect(options => On(bad, WebSocketClient.Over(options, uri)));
            }
            else
            {
                guest = Place.Connect(options => On(bad, options));
            }
            Server = Place.LogIn(guest);
            Server.Admit();
        }

        static NetClientOptions On(BadNetwork? bad, NetClientOptions options) =>
            bad?.Attach(options) ?? options;

        public RealPlace Place { get; }
        public List<Heard> Heard => guest.Heard;
        public Connection Client => guest.Connection;
        public Connection Server { get; }

        public void Dispose()
        {
            listener?.Dispose();
            Place.Dispose();
        }
    }

    static bool Matches(List<Heard> heard, List<byte[]> sent)
    {
        var got = heard.Where(one => one.Kind == ReceivedKind.Message).ToList();
        return got.Count == sent.Count
            && got.Zip(sent).All(pair => pair.First.Bytes.AsSpan().SequenceEqual(pair.Second));
    }

    [Test]
    [MethodDataSource(nameof(Carriers))]
    [DisplayName(
        "B, E: messages of every size arrive once and in order, then a goodbye with its reason, on $carrier"
    )]
    public async Task WholeSession(Carrier carrier)
    {
        using var session = new Session(carrier);
        var rng = new SimRandom(1);
        var (up, down) = (new List<byte[]>(), new List<byte[]>());
        for (var i = 0; i < 200; i++)
        {
            foreach (
                var (connection, sent) in new[] { (session.Client, up), (session.Server, down) }
            )
            {
                var message = new byte[rng.Chance(5) ? 60_000 : rng.Below(2_000)];
                rng.Fill(message);
                sent.Add(message);
                connection.Append(message);
            }
            session.Place.Step();
        }
        session.Place.Until(() =>
            session.Heard.Count(ReceivedKind.Message) == 200
            && session.Place.AtServer.Count(ReceivedKind.Message) == 200
        );
        session.Place.Until(() =>
            session.Server.Stats is { Unacknowledged: 0, RoundTrip.Ticks: > 0 }
        );
        var stats = session.Server.Stats;
        session.Server.Append([9]);
        down.Add([9]);
        session.Server.Close(7, CloseMode.Drain);
        session.Place.Until(() =>
            session.Heard.Has(ReceivedKind.Down) && session.Place.AtServer.Has(ReceivedKind.Down)
        );

        await Assert.That(session.Place.AtServer[0].Bytes).IsEquivalentTo("hi"u8.ToArray());
        await Assert
            .That(Matches(session.Place.AtServer, up) && Matches(session.Heard, down))
            .IsTrue();
        await Assert.That(stats.IsOnUdp).IsEqualTo(carrier == Carrier.Udp);
        await Assert.That(session.Server.OfferedUdpPort > 0).IsEqualTo(carrier == Carrier.Udp);
        await Assert
            .That(IPAddress.IsLoopback(session.Server.RemoteAddress.ToEndPoint().Address))
            .IsTrue();
        await Assert
            .That((session.Heard[^1].Cause, session.Heard[^1].Reason))
            .IsEqualTo((DownCause.PeerReason, 7U));
        await Assert
            .That((session.Place.AtServer[^1].Cause, session.Place.AtServer[^1].Reason))
            .IsEqualTo((DownCause.Local, 7U));
        await Assert.That(session.Client.Append([1]) || session.Server.Append([1])).IsFalse();
    }

    [Test]
    [MethodDataSource(nameof(Carriers))]
    [DisplayName(
        "A bad network delays each way on the real clock, and another thread may change it while messages go through: on $carrier"
    )]
    public async Task OnABadNetwork(Carrier carrier)
    {
        var path = new SimPath { Delay = TimeSpan.FromMilliseconds(40) };
        var bad = new BadNetwork(path);
        using var session = new Session(carrier, bad: bad);
        var place = session.Place;
        place.OnServer = one =>
        {
            if (one.Kind == ReceivedKind.Message)
                session.Server.Append(one.Bytes);
        };
        session.Client.Append([1]);
        var echoed = place.Until(() => session.Heard.Has(ReceivedKind.Message));
        var isOver = false;
        var changing = Task.Run(() =>
        {
            while (!Volatile.Read(ref isOver))
            {
                bad.Path = path with { IsUp = carrier == Carrier.Udp };
                bad.Path = path with { Jitter = path.Delay };
                bad.Path = path with { Delay = default, BytesPerSecond = 2_000_000 };
                Thread.Sleep(1);
            }
        });
        var rng = new SimRandom(2);
        var sent = new List<byte[]> { new byte[] { 1 } };
        try
        {
            for (var i = 0; i < 200; i++)
            {
                var message = new byte[1 + rng.Below(4_000)];
                rng.Fill(message);
                sent.Add(message);
                session.Client.Append(message);
                place.Step();
            }
            place.Until(() => session.Heard.Count(ReceivedKind.Message) == sent.Count);
            session.Client.Close(7, CloseMode.Drain);
            place.Until(() => place.AtServer.Has(ReceivedKind.Down));
        }
        finally
        {
            Volatile.Write(ref isOver, true);
        }
        await changing;

        await Assert.That(echoed.TotalMilliseconds).IsBetween(80, 1_000);
        await Assert.That(Matches(session.Heard, sent)).IsTrue();
        await Assert.That(session.Server.Stats.IsOnUdp).IsEqualTo(carrier == Carrier.Udp);
        await Assert.That(place.AtServer[^1].Reason).IsEqualTo(7U);
    }

    [Test]
    [DisplayName("A client on a bad network hears at once that its server is gone, on $carrier")]
    [Arguments(Carrier.Tls)]
    [Arguments(Carrier.WebSocket)]
    public async Task LosesServerOnABadNetwork(Carrier carrier)
    {
        var bad = new BadNetwork(new SimPath { Delay = TimeSpan.FromMilliseconds(40) });
        using var session = new Session(carrier, bad: bad);
        session.Place.ServerRuns = session.Place.Receives = session.Place.FlushesAll = false;
        session.Place.Server.Dispose();
        var took = session.Place.Until(() => session.Heard.Has(ReceivedKind.Down));

        await Assert.That(session.Heard[^1].Cause).IsEqualTo(DownCause.Lost);
        await Assert.That(took.TotalSeconds).IsLessThan(2);
    }

    [Test]
    [MethodDataSource(nameof(Carriers))]
    [DisplayName(
        "F: a loop that reads little at a time gets everything, far more than one window, on $carrier"
    )]
    public async Task SlowLoop(Carrier carrier)
    {
        using var session = new Session(
            carrier,
            options => options with { ReceivedMessages = 4, ReceivedBytes = 1 << 17 }
        );
        for (var i = 0; i < 60; i++)
            session.Client.Append(new byte[25_000]);
        session.Place.Until(
            () => session.Place.AtServer.Count(ReceivedKind.Message) == 60,
            seconds: 20
        );

        await Assert.That(session.Place.AtServer.Has(ReceivedKind.Down)).IsFalse();
    }

    [Test]
    [MethodDataSource(nameof(Carriers))]
    [DisplayName("G: four idle seconds are neither silence nor lag, on $carrier")]
    public async Task Idle(Carrier carrier)
    {
        using var session = new Session(carrier);
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        session.Place.Until(() =>
            System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalSeconds > 4
        );
        ReceivedKind[] expected = [ReceivedKind.Up];

        await Assert.That(session.Heard.Select(one => one.Kind)).IsEquivalentTo(expected);
        await Assert
            .That(
                session
                    .Place.AtServer.Select(one => one.Kind)
                    .Where(kind => kind != ReceivedKind.AddressChanged)
            )
            .IsEquivalentTo(expected);
    }

    [Test]
    [MethodDataSource(nameof(Carriers))]
    [DisplayName(
        "C4: a client that takes nothing is closed once its queue is full, and nobody waits for it, on $carrier"
    )]
    public async Task Overflows(Carrier carrier)
    {
        using var session = new Session(
            carrier,
            options => options with { AfterLogin = new NetLimits(256 << 10, 64 << 10, 400_000) }
        );
        var accepted = 0;
        while (accepted < 100 && session.Server.Append(new byte[20_000]))
        {
            accepted++;
            session.Place.Server.Flush();
            session.Place.Server.PumpWorker(0);
        }
        session.Place.Until(() => session.Place.AtServer.Has(ReceivedKind.Down));

        await Assert.That(accepted).IsBetween(15, 40);
        await Assert
            .That((session.Place.AtServer[^1].Cause, session.Place.AtServer[^1].Reason))
            .IsEqualTo((DownCause.Overflow, NetReason.Overflow));
        await Assert.That(session.Place.Server.Stats.Overflowed).IsEqualTo(1);
    }
}
