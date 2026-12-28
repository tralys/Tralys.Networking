using System.Runtime.CompilerServices;
using Tralys.Networking.Boundary;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Endpoints;

namespace Tralys.Networking.Tests.Simulated;

public class SimTests
{
    static readonly SimPath wifi = new() { Delay = TimeSpan.FromMilliseconds(20) };

    static readonly SimPath mobile = new()
    {
        Delay = TimeSpan.FromMilliseconds(50),
        Jitter = TimeSpan.FromMilliseconds(20),
        LossPercent = 3,
        TwicePercent = 1,
    };

    static NetClientOptions Small(NetClientOptions options) =>
        options with
        {
            Limits = new NetLimits(1 << 16, 1 << 14, 1 << 16),
            ReceivedMessages = 16,
            ReceivedBytes = 1 << 15,
        };

    [Test]
    [DisplayName("The same seed gives the same run, to the tick, and another seed another one")]
    public async Task Repeats()
    {
        var first = Run(1);
        var second = Run(1);
        var other = Run(2);

        await Assert.That(second).IsEqualTo(first);
        await Assert.That(other).IsNotEqualTo(first);

        static string Run(ulong seed)
        {
            using var place = new SimPlace(seed);
            var client = place.Connect(mobile);
            var atServer = place.LogIn(client);
            var up = place.Now;
            atServer.Admit();
            for (var i = 0; i < 50; i++)
            {
                atServer.Append(new byte[2_000]);
                client.Connection.Append(new byte[100]);
                place.Pass(TimeSpan.FromMilliseconds(50));
            }
            return $"{up} {atServer.Stats} {client.Connection.Stats}";
        }
    }

    [Test]
    [DisplayName(
        "A session survives a new network, a router that forgets, and ten seconds without any that begin at whatever moment of a move"
    )]
    public async Task Survives()
    {
        var wrong = new List<string>();
        for (var seed = 1; seed <= 60; seed++)
        {
            using var place = new SimPlace((ulong)seed);
            var client = place.Connect(wifi);
            var atServer = place.LogIn(client);
            client.Device.Roam(mobile);
            client.Client.OnNetworkChanged();
            var roamed = place.Until(() =>
                atServer.RemoteAddress.ToEndPoint().Address.Equals(client.Device.Address)
            );
            client.Device.Remap();
            client.Connection.Append([1]);
            var remapped = place.Until(() =>
                place.AtServer.Count(ReceivedKind.AddressChanged) >= 2
            );
            place.Pass(TimeSpan.FromSeconds(1));
            client.Device.Roam(mobile);
            client.Client.OnNetworkChanged();
            place.Pass(TimeSpan.FromMilliseconds(5 * seed));
            client.Device.Path = mobile with { IsUp = false };
            place.Pass(TimeSpan.FromSeconds(10));
            client.Device.Path = mobile;
            atServer.Append([2]);
            var back = place.Until(() =>
                client.IsDown || client.Heard.Exists(one => one.Bytes is [2])
            );
            if (
                roamed.TotalSeconds >= 1
                || remapped.TotalSeconds >= 3
                || back.TotalSeconds >= 4
                || client.IsDown
                || place.AtServer.Has(ReceivedKind.Down)
                || !client.Heard.Has(ReceivedKind.Silent)
                || !client.Heard.Has(ReceivedKind.Heard)
            )
                wrong.Add($"seed {seed}: {roamed}, {remapped}, {back}, down {client.IsDown}");
        }

        await Assert.That(wrong).IsEmpty();
    }

    [Test]
    [DisplayName(
        "H4: 2,000 clients who all log in at once from 100 ms away are all in within 6 s, UDP passing: $passesUdp"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Storm(bool passesUdp)
    {
        using var place = new SimPlace(
            4,
            options =>
                options with
                {
                    Workers = 2,
                    UdpPorts = [0, 0],
                    NotLoggedIn = new GateLimits(4_096, 4_096, 16),
                    Handshaking = new GateLimits(1_024, 1_024, 16),
                }
        );
        place.OnServer = one =>
        {
            if (one.Kind == ReceivedKind.Up)
                one.Connection.Admit();
        };
        for (var i = 0; i < 2_000; i++)
            place.Connect(
                new SimPath { Delay = TimeSpan.FromMilliseconds(50), PassesUdp = passesUdp },
                change: Small
            );
        var took = place.Until(() => place.Clients.TrueForAll(client => client.IsUp));

        await Assert.That(took.TotalSeconds).IsLessThan(6);
        await Assert.That(place.Clients.Exists(client => client.IsDown)).IsFalse();
        await Assert.That(place.Server.Stats.NotLoggedIn).IsEqualTo(0);
    }

    [Test]
    [Category(Seeds.Category)]
    [DisplayName(
        "B, E, F: of 400 clients that come, talk, move, lose their network, vanish and leave, each hears and is heard in order and in full, each Up has one Down, and nothing is still held"
    )]
    public async Task Soak()
    {
        var seeds = Seeds.Scaled(1, usuallyFrom: 5);
        var failures = new List<string>();
        var (ups, received, timedOut) = (0, 0, 0L);
        foreach (var seed in seeds)
        {
            using var crowd = new Crowd(seed);
            try
            {
                crowd.Run();
            }
            catch (Exception thrown)
            {
                failures.Add($"seed {seed}: {thrown.Message}");
            }
            ups += crowd.Ups;
            received += crowd.Received;
            timedOut += crowd.TimedOut;
        }

        await Assert.That(failures).IsEmpty();
        await Assert.That(ups).IsGreaterThan(250 * seeds.Length);
        await Assert.That(received).IsGreaterThan(1_000 * seeds.Length);
        await Assert.That(timedOut).IsGreaterThan(0);
    }

    [Test]
    [DisplayName(
        "Drain: on TLS nobody is gone before it has heard everything, and one that vanished is waited for no longer than allowed: vanished $hasVanished"
    )]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DrainsTls(bool hasVanished)
    {
        using var place = new SimPlace(11, options => options with { UdpPorts = [] });
        var far = new SimPath { Delay = TimeSpan.FromMilliseconds(200) };
        var client = place.Connect(far);
        place.LogIn(client).Append(new byte[8_000]);
        client.Device.Path = far with { IsUp = !hasVanished };
        place.Server.BeginDrain(9, TimeSpan.FromSeconds(3));
        var took = place.Until(() => place.Server.IsDrained);

        await Assert.That(client.IsDown).IsEqualTo(!hasVanished);
        await Assert
            .That(client.Heard.Exists(one => one.Bytes.Length == 8_000))
            .IsEqualTo(!hasVanished);
        await Assert.That(client.Heard.Exists(one => one.Reason == 9)).IsEqualTo(!hasVanished);
        await Assert.That(took.TotalSeconds).IsBetween(hasVanished ? 2.9 : 0.4, 3.5);
    }

    [Test]
    [DisplayName(
        "M5: with the network gone for good the server ends the $limit s it was set to after silence began, and the client 5 s later, as each says of itself, UDP passing: $passesUdp"
    )]
    [Arguments(true, 15)]
    [Arguments(false, 15)]
    [Arguments(true, 10)]
    [Arguments(false, 25)]
    public async Task GivesUp(bool passesUdp, int limit)
    {
        using var place = new SimPlace(
            35,
            options => options with { SilenceLimit = TimeSpan.FromSeconds(limit) }
        );
        var client = place.Connect(wifi with { PassesUdp = passesUdp });
        var atServer = place.LogIn(client);
        place.Pass(TimeSpan.FromSeconds(1));
        client.Device.Path = wifi with { IsUp = false };
        client.Connection.Append([1]);
        atServer.Append([1]);
        var untilServer = place.Until(() => place.AtServer.Has(ReceivedKind.Down));
        var untilClient = untilServer + place.Until(() => client.IsDown);

        // On TLS silence begins once nothing has come for a second.
        await Assert.That(untilServer.TotalSeconds).IsBetween(limit - 0.1, limit + 1.1);
        await Assert.That(untilClient.TotalSeconds).IsBetween(limit + 4.9, limit + 6.1);
        await Assert.That(atServer.SilenceLimit.TotalSeconds).IsEqualTo(limit);
        await Assert.That(client.Connection.SilenceLimit.TotalSeconds).IsEqualTo(limit + 5);
        await Assert.That(place.AtServer[^1].Cause).IsEqualTo(DownCause.Timeout);
        await Assert.That(client.Heard[^1].Cause).IsEqualTo(DownCause.Timeout);
    }

    [Test]
    [DisplayName(
        "C2: the reason a client gave stays when it is closed before its last messages are taken, on UDP $passesUdp"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FirstReasonStays(bool passesUdp)
    {
        using var place = new SimPlace(6, options => options with { ReceivedMessages = 4 });
        var client = place.Connect(wifi with { PassesUdp = passesUdp });
        var atServer = place.LogIn(client);
        place.Receives = false;
        for (var i = 0; i < 10; i++)
            client.Connection.Append([1]);
        client.Connection.Close(5, CloseMode.Drain);
        place.Pass(TimeSpan.FromSeconds(1));
        atServer.Close(7, CloseMode.Abort);
        place.Pass(TimeSpan.FromSeconds(1));
        place.Receives = true;
        place.Until(() => place.AtServer.Has(ReceivedKind.Down));

        await Assert.That(place.AtServer.Count(ReceivedKind.Message)).IsLessThan(10);
        await Assert
            .That((place.AtServer[^1].Cause, place.AtServer[^1].Reason))
            .IsEqualTo((DownCause.PeerReason, 5U));
    }

    [Test]
    [DisplayName(
        "C3: a client that missed the goodbye hears its reason when it is back $away s later, for as long as it looks for a server whose limit is $limit s"
    )]
    [Arguments(1, 15)]
    [Arguments(19.5, 15)]
    [Arguments(64.5, 60)]
    public async Task MissedGoodbye(double away, int limit)
    {
        using var place = new SimPlace(
            6,
            options =>
                options with
                {
                    SilenceLimit = TimeSpan.FromSeconds(limit),
                    ResetKey = new byte[32],
                }
        );
        var client = place.Connect(wifi);
        var atServer = place.LogIn(client);
        client.Device.Path = wifi with { PassesUdp = false };
        atServer.Close(5, CloseMode.Abort);
        place.Pass(TimeSpan.FromSeconds(away));
        var counted = place.Server.Stats.Connections;
        client.Device.Path = wifi;
        var took = place.Until(() => client.IsDown);

        await Assert.That(counted).IsEqualTo(0);
        await Assert.That(took.TotalSeconds).IsLessThan(2);
        await Assert
            .That((client.Heard[^1].Cause, client.Heard[^1].Reason))
            .IsEqualTo((DownCause.PeerReason, 5U));
    }

    [Test]
    [DisplayName(
        "C3: a client whose goodbyes are lost says so until the server knows, and is not drained before"
    )]
    public async Task LostGoodbye()
    {
        using var place = new SimPlace(15);
        var client = place.Connect(wifi);
        place.LogIn(client);
        client.Device.Path = wifi with { PassesUdp = false };
        client.Connection.Close(5, CloseMode.Abort);
        place.Pass(TimeSpan.FromMilliseconds(60));
        var isEarly = client.Client.IsDrained;
        client.Device.Path = wifi;
        var took = place.Until(() => client.Client.IsDrained);

        await Assert.That(client.IsDown).IsTrue();
        await Assert.That(isEarly).IsFalse();
        await Assert.That(took.TotalSeconds).IsLessThan(0.5);
        await Assert
            .That((place.AtServer[^1].Cause, place.AtServer[^1].Reason))
            .IsEqualTo((DownCause.PeerReason, 5U));
    }

    [Test]
    [DisplayName(
        "C3: a server is not drained while a client that missed the goodbye does not know, though that client says nothing"
    )]
    public async Task DrainsPastLoss()
    {
        using var place = new SimPlace(16);
        var client = place.Connect(wifi);
        place.LogIn(client);
        place.Server.BeginDrain(9, Timeout.InfiniteTimeSpan);
        client.Device.Path = wifi with { PassesUdp = false };
        place.Pass(TimeSpan.FromMilliseconds(60));
        var isEarly = place.Server.IsDrained;
        client.Device.Path = wifi;
        var took = place.Until(() => place.Server.IsDrained);

        await Assert.That(isEarly).IsFalse();
        await Assert
            .That((client.Heard[^1].Cause, client.Heard[^1].Reason))
            .IsEqualTo((DownCause.PeerReason, 9U));
        await Assert.That(took.TotalSeconds).IsLessThan(0.5);
    }

    [Test]
    [DisplayName(
        "C3: a server that drains waits for no answer from a client that UDP never reached"
    )]
    public async Task DrainsWhileDialling()
    {
        using var place = new SimPlace(28);
        place.Connect(wifi with { PassesUdp = false });
        place.Pass(TimeSpan.FromSeconds(1));
        var held = place.Server.Held.Sessions;
        place.Server.BeginDrain(9, TimeSpan.FromSeconds(8));
        var took = place.Until(() => place.Server.IsDrained);

        await Assert.That(held).IsEqualTo(1);
        await Assert.That(took.TotalSeconds).IsLessThan(0.5);
    }

    [Test]
    [DisplayName(
        "C3: a client that gives up while it tries UDP in vain is drained at once, as its server hears of it on TLS"
    )]
    public async Task GivesUpWhileDialling()
    {
        using var place = new SimPlace(28);
        var client = place.Connect(wifi with { PassesUdp = false });
        place.Pass(TimeSpan.FromSeconds(1));
        client.Connection.Close(5, CloseMode.Abort);
        var took = place.Until(() => client.Client.IsDrained);

        await Assert.That(client.IsDown).IsTrue();
        await Assert.That(took.TotalSeconds).IsLessThan(0.5);
    }

    [Test]
    [ParallelGroup(RealTime.Group)]
    [DisplayName("A loop does not wait when a drain's time is up by exactly a millisecond")]
    public async Task ParksPastDrain()
    {
        var time = new Hands();
        using var server = new NetServer(
            new NetServerOptions
            {
                Listen = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0),
                UdpPorts = [],
                Time = time,
            }
        );
        server.BeginDrain(1, TimeSpan.FromMilliseconds(1));
        // Or the bell that a drain rings would end the wait by itself.
        server.TryReceive(out _);
        time.Pass(0.002);
        var parked = new Thread(() => server.Park(TimeSpan.FromSeconds(10)))
        {
            IsBackground = true,
        };
        parked.Start();

        await Assert.That(parked.Join(3_000)).IsTrue();
    }

    [Test]
    [ParallelGroup(RealTime.Group)]
    [DisplayName(
        "A loop that waits for as long as it likes still cuts a drain off when its time is up, and then waits again: allowed $allowed ms"
    )]
    [Arguments(200)]
    [Arguments(0)]
    public async Task ParksWithinDrain(int allowed)
    {
        var time = new Hands();
        using var server = new NetServer(
            new NetServerOptions
            {
                Listen = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0),
                UdpPorts = [],
                Time = time,
            }
        );
        server.BeginDrain(1, TimeSpan.FromMilliseconds(allowed));
        // Or the bell that a drain rings would end the wait by itself.
        if (allowed > 0)
            server.TryReceive(out _);
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        server.Park(TimeSpan.FromSeconds(10));
        var first = System.Diagnostics.Stopwatch.GetElapsedTime(began);
        time.Pass(allowed / 1_000.0);
        server.TryReceive(out _);
        began = System.Diagnostics.Stopwatch.GetTimestamp();
        server.Park(TimeSpan.FromMilliseconds(100));
        var second = System.Diagnostics.Stopwatch.GetElapsedTime(began);

        await Assert.That(first.TotalSeconds).IsLessThan(3);
        await Assert.That(second.TotalMilliseconds).IsGreaterThan(80);
    }

    [Test]
    [DisplayName(
        "C2, E: a connection closed with a reason and then disposed is Down with that reason, UDP passing: $passesUdp"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DisposedWhileClosing(bool passesUdp)
    {
        using var place = new SimPlace(29);
        var client = place.Connect(wifi with { PassesUdp = passesUdp });
        var atServer = place.LogIn(client);
        client.Device.Path = wifi with { IsUp = false };
        client.Connection.Append([1]);
        client.Connection.Close(5, CloseMode.Drain);
        atServer.Append([1]);
        atServer.Close(6, CloseMode.Drain);
        place.Pass(TimeSpan.FromMilliseconds(20));
        client.Client.Dispose();
        place.Server.Dispose();
        place.Settle();

        await Assert.That(client.Heard[^1].Reason).IsEqualTo(5U);
        await Assert.That(place.AtServer[^1].Reason).IsEqualTo(6U);
    }

    [Test]
    [DisplayName(
        "C4: a client that overfills its queue hears Overflow, at whatever moment of its login"
    )]
    public async Task OverfillsWhileDialling()
    {
        var causes = new HashSet<DownCause>();
        for (var after = 0; after <= 200; after += 10)
        {
            using var place = new SimPlace(30);
            var client = place.Connect(
                wifi,
                change: options =>
                    options with
                    {
                        Limits = new NetLimits(1 << 16, 1 << 14, 1 << 16),
                    }
            );
            place.Pass(TimeSpan.FromMilliseconds(after));
            while (client.Connection.Append(new byte[1 << 14])) { }
            place.Until(() => client.IsDown);
            causes.Add(client.Heard[^1].Cause);
        }

        await Assert.That(causes).IsEquivalentTo([DownCause.Overflow]);
    }

    [Test]
    [DisplayName(
        "M8: a path that stops carrying a lone large message is noticed, though small packets still pass and none was full"
    )]
    public async Task Narrows()
    {
        using var place = new SimPlace(32);
        var client = place.Connect(wifi);
        var atServer = place.LogIn(client);
        place.Pass(TimeSpan.FromSeconds(1));
        client.Device.Path = wifi with { LargestPacket = 1_100 };
        atServer.Append(new byte[1_120]);
        var took = place.Until(() => place.AtServer.Has(ReceivedKind.Silent));

        await Assert.That(took.TotalSeconds).IsLessThan(8);
    }

    [Test]
    [DisplayName(
        "M2: a network reported after $away s without any, at a limit of $limit s, is used by the next socket though it is there only after the report, and so is the next one"
    )]
    [Arguments(300, 600)]
    [Arguments(1_800, 3_600)]
    public async Task ReportedLate(int away, int limit)
    {
        using var place = new SimPlace(
            6,
            options => options with { SilenceLimit = TimeSpan.FromSeconds(limit) }
        );
        var client = place.Connect(wifi);
        place.LogIn(client);
        var took = new List<double>();
        for (var i = 0; i < 2; i++)
        {
            client.Device.Path = wifi with { IsUp = false };
            place.Pass(TimeSpan.FromSeconds(away));
            // It is there a moment after it was reported.
            client.Client.OnNetworkChanged();
            place.Pass(TimeSpan.FromMilliseconds(100));
            client.Device.Roam(wifi);
            took.Add(place.Until(() => !client.Connection.IsSilent || client.IsDown).TotalSeconds);
            // The server replaces the ids that the search has used.
            place.Pass(TimeSpan.FromSeconds(1));
        }

        await Assert.That(client.IsDown).IsFalse();
        await Assert.That(took.Max()).IsLessThan(1.2);
    }

    [Test]
    [DisplayName(
        "M2: a change of network is followed at once, however long the search before it had to make its ids last"
    )]
    public async Task ReportedAfterALongSearch()
    {
        using var place = new SimPlace(
            7,
            options => options with { SilenceLimit = TimeSpan.FromHours(1) }
        );
        var client = place.Connect(wifi);
        place.LogIn(client);
        client.Device.Path = wifi with { IsUp = false };
        place.Pass(TimeSpan.FromMinutes(30));
        var took = Roam();
        place.Pass(TimeSpan.FromSeconds(10));
        took = Roam();

        await Assert.That(took.TotalSeconds).IsLessThan(1.2);

        TimeSpan Roam()
        {
            client.Device.Roam(wifi);
            client.Client.OnNetworkChanged();
            return place.Until(() => client.Connection.IsSilent)
                + place.Until(() => !client.Connection.IsSilent);
        }
    }

    [Test]
    [DisplayName(
        "S7: a login that has ended on UDP is up, though the client reads of it only when its time is over"
    )]
    public async Task UpAtTheLast()
    {
        using var place = new SimPlace(92);
        var began = place.Now;
        var client = place.Connect(wifi with { Delay = TimeSpan.FromMilliseconds(100) });
        place.Until(() => place.AtServer.Has(ReceivedKind.Up));
        var wasUp = client.IsUp;
        place.Clients.Remove(client);
        place.Pass(NetTiming.Login - (place.Now - began) + TimeSpan.FromMilliseconds(100));
        place.Clients.Add(client);
        place.Pass(TimeSpan.FromSeconds(1));

        await Assert.That(wasUp).IsFalse();
        await Assert.That(client.IsUp).IsTrue();
        await Assert.That(client.IsDown).IsFalse();
    }

    [Test]
    [DisplayName(
        "M2: a client whose server has two families looks for a way only through the one its network has, and names the address it ends on"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OtherFamily(bool movesToV6)
    {
        using var place = new SimPlace(33);
        var network = new TwoFamilies();
        var client = place.Connect(wifi, change: network.Under);
        place.LogIn(client);
        var before = client.Connection.RemoteAddress;
        client.Device.Roam(wifi with { IsUp = false });
        (network.HasV4, network.HasV6) = (!movesToV6, movesToV6);
        place.Pass(TimeSpan.FromSeconds(7));
        client.Device.Path = wifi;
        client.Heard.Clear();
        var took = place.Until(() => client.Heard.Has(ReceivedKind.Heard));
        place.Pass(TimeSpan.FromMilliseconds(100));

        await Assert.That(took.TotalSeconds).IsLessThan(0.6);
        await Assert.That(network.Wasted).IsEqualTo(0);
        await Assert.That(client.Connection.RemoteAddress.IsV4).IsEqualTo(!movesToV6);
        await Assert.That(client.Heard.Has(ReceivedKind.AddressChanged)).IsEqualTo(movesToV6);
        await Assert.That(client.Connection.RemoteAddress == before).IsEqualTo(!movesToV6);
    }

    [Test]
    [DisplayName(
        "S7: a client is Down in 15 s, with a lookup that cannot be called off or a TLS that takes most of them: stuck $isStuck"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OneDeadline(bool isStuck)
    {
        using var place = new SimPlace(34);
        var client = isStuck
            ? place.Connect(wifi, change: new TwoFamilies { NeverDials = true }.Under)
            : place.Connect(wifi with { Delay = TimeSpan.FromSeconds(2) });
        var took = place.Until(() => client.IsDown);

        await Assert.That(took.TotalSeconds).IsBetween(14.9, 15.2);
        await Assert.That(client.Heard[^1].Cause).IsEqualTo(DownCause.Timeout);
    }

    [Test]
    [DisplayName(
        "H3: on TLS more than half a million messages at once are read no faster than a session may send them, and none is lost"
    )]
    public async Task FloodsOnTls()
    {
        const int many = 700_000;
        using var place = new SimPlace(31, options => options with { UdpPorts = [] })
        {
            KeepsHeard = false,
        };
        var got = 0;
        place.OnServer = one =>
        {
            got += one.Kind == ReceivedKind.Message ? 1 : 0;
            if (one.Kind == ReceivedKind.Up)
                one.Connection.Admit();
        };
        var client = place.Connect(new SimPath { Delay = TimeSpan.FromMilliseconds(1) });
        place.Until(() => client.IsUp);
        for (var i = 0; i < many; i++)
            client.Connection.Append([]);
        place.Pass(TimeSpan.FromMilliseconds(300));
        var early = got;
        place.Pass(TimeSpan.FromSeconds(2));

        await Assert.That(early).IsBetween(500_000, 620_000);
        await Assert.That(got).IsEqualTo(many);
        await Assert.That(client.IsDown).IsFalse();
    }

    [Test]
    [DisplayName(
        "H3, C1: a session on TLS that is closed while it rests from a flood is read again once it may be, not when its goodbye runs out"
    )]
    public async Task ClosedWhileResting()
    {
        using var place = new SimPlace(36, options => options with { UdpPorts = [] })
        {
            KeepsHeard = false,
        };
        var isDown = false;
        Connection? atServer = null;
        place.OnServer = one =>
        {
            isDown |= one.Kind == ReceivedKind.Down;
            if (one.Kind != ReceivedKind.Up)
                return;
            atServer = one.Connection;
            atServer.Admit();
        };
        var client = place.Connect(new SimPath { Delay = TimeSpan.FromMilliseconds(1) });
        place.Until(() => client.IsUp && atServer is not null);
        for (var i = 0; i < 600_000; i++)
            client.Connection.Append([]);
        place.Pass(TimeSpan.FromMilliseconds(150));
        atServer?.Close(5, CloseMode.Drain);
        var took = place.Until(() => isDown);

        await Assert.That(took.TotalSeconds).IsLessThan(2);
    }

    [Test]
    [DisplayName(
        "C1: a drain before the login is through delivers what was appended, and ends at once when nothing was, UDP passing: $passesUdp"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DrainsEarly(bool passesUdp)
    {
        using var place = new SimPlace(17);
        var said = place.Connect(wifi with { PassesUdp = passesUdp });
        var silent = place.Connect(wifi with { PassesUdp = passesUdp });
        said.Connection.Append([1, 2]);
        said.Connection.Close(4, CloseMode.Drain);
        silent.Connection.Close(4, CloseMode.Drain);
        place.Pass(TimeSpan.FromMilliseconds(10));
        var isGone = silent.IsDown;
        place.Until(() => place.AtServer.Has(ReceivedKind.Down) && said.IsDown);

        await Assert.That(isGone).IsTrue();
        await Assert.That(place.AtServer.Count(ReceivedKind.Up)).IsEqualTo(1);
        await Assert.That(place.AtServer.Exists(one => one.Bytes is [1, 2])).IsTrue();
        await Assert.That(place.AtServer[^1].Reason).IsEqualTo(4U);
    }

    [Test]
    [DisplayName(
        "C1, C2, E: a client that closes at whatever moment of its login, on UDP or TLS, is Down once with its reason, and a server that has it Up hears of it, and of all it said before a drain"
    )]
    public async Task ClosesWhileDialling()
    {
        using var place = new SimPlace(73);
        var closing = new List<(SimGuest Client, TimeSpan At, CloseMode Mode, bool HasSaid)>();
        foreach (var passesUdp in new[] { true, false })
            for (var moment = 0; moment < 50; moment++)
                foreach (
                    var (mode, hasSaid) in new[]
                    {
                        (CloseMode.Abort, false),
                        (CloseMode.Drain, false),
                        (CloseMode.Drain, true),
                    }
                )
                {
                    var path = wifi with
                    {
                        Jitter = TimeSpan.FromMilliseconds(10),
                        PassesUdp = passesUdp,
                    };
                    // Without UDP a login has nothing new to try for three seconds.
                    var from = passesUdp ? 0 : 2_900;
                    closing.Add(
                        (
                            place.Connect(path, change: Small),
                            TimeSpan.FromMilliseconds(from + (moment * 10)),
                            mode,
                            hasSaid
                        )
                    );
                }
        var wereUp = new HashSet<uint>();
        while (place.Now < TimeSpan.FromSeconds(4))
        {
            foreach (var (i, (client, at, mode, hasSaid)) in closing.Index())
            {
                if (at != place.Now)
                    continue;
                if (client.IsUp)
                    wereUp.Add((uint)i);
                if (hasSaid)
                    client.Connection.Append(BitConverter.GetBytes((uint)i));
                client.Connection.Close((uint)i, mode);
            }
            place.Pass(TimeSpan.FromMilliseconds(5));
            place.Clients.RemoveAll(client => client.IsDown && client.Client.IsDrained);
        }
        place.Pass(TimeSpan.FromSeconds(12));
        var read = place
            .AtServer.Where(one => one.Kind == ReceivedKind.Message)
            .Select(one => BitConverter.ToUInt32(one.Bytes))
            .ToHashSet();
        var ends = place.AtServer.Where(one => one.Kind == ReceivedKind.Down).ToList();
        var told = ends.Where(one => one.Cause == DownCause.PeerReason)
            .Select(one => one.Reason)
            .ToHashSet();
        var wrong = closing
            .Index()
            .Where(one =>
            {
                var (reason, (client, _, _, hasSaid)) = ((uint)one.Index, one.Item);
                return client.Heard.Count(ReceivedKind.Down) != 1
                    || client.Heard[^1].Kind != ReceivedKind.Down
                    || client.Heard[^1].Reason != reason
                    || read.Contains(reason) != hasSaid
                    || ((hasSaid || wereUp.Contains(reason)) && !told.Contains(reason));
            })
            .Select(one =>
                $"{one.Index} at {one.Item.At.TotalMilliseconds} ms: {string.Join(' ', one.Item.Client.Heard.Select(each => $"{each.Kind} {each.Reason}"))}"
            );

        await Assert.That(wrong).IsEmpty();
        await Assert.That(wereUp.Count).IsBetween(50, 250);
        await Assert.That(ends.Count).IsEqualTo(place.AtServer.Count(ReceivedKind.Up));
        await Assert.That(ends.Exists(one => one.Cause == DownCause.Timeout)).IsFalse();
        await Assert.That(place.Server.Held).IsEqualTo((0, 0, 0, 0, 0));
    }

    [Test]
    [DisplayName(
        "C1, C2: a client sent away within 100 ms of its login hears why, though it may not have heard yet that it is up, and first what it was told before a drain"
    )]
    public async Task SentAwayAtOnce()
    {
        const uint reason = 7;
        using var place = new SimPlace(74);
        var toClose = new List<(TimeSpan At, Connection Connection, bool IsDrain)>();
        var ups = 0;
        place.OnServer = one =>
        {
            if (one.Kind != ReceivedKind.Up)
                return;
            var at = place.Now + TimeSpan.FromMilliseconds(ups / 2 * 5);
            toClose.Add((at, one.Connection, ups++ % 2 == 0));
        };
        for (var i = 0; i < 40; i++)
            place.Connect(wifi with { LossPercent = 20 }, change: Small);
        while (place.Now < TimeSpan.FromSeconds(15))
        {
            foreach (var (_, connection, isDrain) in toClose.Where(one => one.At <= place.Now))
            {
                if (isDrain)
                    connection.Append([1]);
                connection.Close(reason, isDrain ? CloseMode.Drain : CloseMode.Abort);
            }
            toClose.RemoveAll(one => one.At <= place.Now);
            place.Pass(TimeSpan.FromMilliseconds(5));
        }
        var toldWhy = place.Clients.Count(client =>
            client.Heard[^1] is { Cause: DownCause.PeerReason, Reason: reason }
        );

        await Assert.That(toldWhy).IsEqualTo(40);
        await Assert
            .That(place.Clients.Count(client => client.Heard.Has(ReceivedKind.Message)))
            .IsEqualTo(20);
        await Assert.That(place.Clients.Exists(client => !client.IsUp)).IsTrue();
    }

    [Test]
    [DisplayName(
        "H5: with a loop that reads nothing, memory stays within its limit though clients close behind what they sent, and whoever sent nothing stays"
    )]
    public async Task ClosedHoarders()
    {
        const int most = 310_000;
        using var place = new SimPlace(
            18,
            options =>
                options with
                {
                    MaxConnections = 10,
                    ReceivedBytes = 1 << 17,
                    ReceivedMessages = 4,
                    ReceiveMemory = most,
                }
        );
        var quiet = place.Connect(wifi);
        place.Until(() => quiet.IsUp);
        var greedy = Enumerable.Range(0, 3).Select(_ => place.Connect(wifi)).ToList();
        place.Until(() => greedy.TrueForAll(one => one.IsUp) && place.AtServer.Count == 4);
        foreach (var one in place.AtServer.Skip(1))
            one.Connection.Admit();
        place.Receives = false;
        foreach (var client in greedy[..2])
        {
            Say(client, 35);
            client.Connection.Close(1, CloseMode.Drain);
        }
        place.Pass(TimeSpan.FromSeconds(1.5));
        Say(greedy[2], 25);
        place.Pass(TimeSpan.FromSeconds(1.5));
        var held = (long)place.Server.Held.ReceiveBlocks * Block.Size;
        place.Receives = true;
        place.Settle();

        await Assert.That(held).IsLessThanOrEqualTo(most);
        await Assert.That(quiet.IsDown || greedy[2].IsDown).IsFalse();

        static void Say(SimGuest client, int messages)
        {
            for (var i = 0; i < messages; i++)
                client.Connection.Append(new byte[4_000]);
        }
    }

    [Test]
    [DisplayName(
        "Drain: a login under way is stopped at once, whether it has a worker yet or not: $hasWorker"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DrainsLogins(bool hasWorker)
    {
        using var place = new SimPlace(7);
        var client = place.Connect(new SimPath { Delay = TimeSpan.FromMilliseconds(200) });
        while (place.Server.Stats.Connections == 0)
        {
            client.Client.Pump();
            place.Time.Advance(TimeSpan.FromMilliseconds(1));
            place.Network.Deliver();
        }
        if (hasWorker)
            place.Server.PumpWorker(0);
        place.Server.BeginDrain(3, TimeSpan.FromSeconds(5));
        var took = place.Until(() => place.Server.IsDrained);
        place.Until(() => client.IsDown);

        await Assert.That(took.TotalSeconds).IsLessThan(1);
        await Assert.That(client.IsUp || place.AtServer.Count > 0).IsFalse();
    }

    [Test]
    [DisplayName(
        "H4: while one sends more than the loop takes, whoever else has something to say gets the next room in the ring, on UDP $passesUdp"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SharesTheRing(bool passesUdp)
    {
        using var place = new SimPlace(6, options => options with { ReceivedMessages = 4 });
        var path = new SimPath { Delay = TimeSpan.FromMilliseconds(1), PassesUdp = passesUdp };
        var greedy = place.Connect(path);
        place.LogIn(greedy);
        var quiet = place.Connect(path);
        place.LogIn(quiet);
        place.Receives = false;
        for (var i = 0; i < 2_000; i++)
            greedy.Connection.Append([1]);
        place.Pass(TimeSpan.FromMilliseconds(200));
        quiet.Connection.Append([2]);
        place.Pass(TimeSpan.FromMilliseconds(200));
        var ahead = 0;
        while (
            ahead < 1_000 && !(place.Server.TryReceive(out var received) && received.Bytes is [2])
        )
        {
            ahead++;
            greedy.Connection.Append([1]);
            greedy.Client.Flush();
            greedy.Client.Pump();
            place.Time.Advance(TimeSpan.FromMilliseconds(1));
            place.Network.Deliver();
            place.Server.PumpWorker(0);
        }

        await Assert.That(ahead).IsLessThan(20);
    }

    [Test]
    [DisplayName("What one device sends changes nothing of when another one's packets arrive")]
    public async Task Neighbours()
    {
        var alone = Run(isBusy: false);
        var beside = Run(isBusy: true);

        await Assert.That(beside).IsEqualTo(alone);

        static string Run(bool isBusy)
        {
            using var place = new SimPlace(21);
            var watched = place.Connect(mobile);
            var other = place.Connect(wifi);
            place.Until(() => watched.IsUp && other.IsUp && place.AtServer.Count == 2);
            var arrivals = new List<TimeSpan>();
            place.OnServer = one =>
            {
                if (one.Connection.Tag is true)
                    arrivals.Add(place.Now);
            };
            var atServer = place.AtServer.Select(one => one.Connection).ToList();
            foreach (var connection in atServer)
            {
                connection.Admit();
                connection.Tag = connection
                    .RemoteAddress.ToEndPoint()
                    .Address.Equals(watched.Device.Address);
            }
            for (var i = 0; i < 400; i++)
            {
                watched.Connection.Append(new byte[200]);
                foreach (var connection in atServer)
                    if (connection.Tag is true)
                        connection.Append(new byte[1_000]);
                if (isBusy)
                    other.Connection.Append(new byte[3_000]);
                // Flushed now, and by steps of one length: a neighbour's packets must not decide when anybody is looked at.
                place.Server.Flush();
                watched.Client.Flush();
                for (var step = 0; step < 10; step++)
                {
                    place.Settle();
                    place.Time.Advance(TimeSpan.FromMilliseconds(1));
                }
            }
            var stats = atServer.Single(one => one.Tag is true).Stats;
            return $"{string.Join(' ', arrivals)} {stats}";
        }
    }

    [Test]
    [DisplayName(
        "H4: a client that goes on talking on simulated TLS keeps its place, as on the real one"
    )]
    public async Task TalkersStay()
    {
        using var place = new SimPlace(
            22,
            options => options with { UdpPorts = [], NotLoggedIn = new GateLimits(2, 2, 2) }
        );
        var talkers = new[] { place.Connect(wifi), place.Connect(wifi) };
        place.Until(() => talkers.All(one => one.IsUp));
        for (var i = 0; i < 60; i++)
        {
            foreach (var one in talkers)
                one.Connection.Append([1]);
            place.Pass(TimeSpan.FromMilliseconds(100));
        }
        var third = place.Connect(wifi);
        place.Pass(TimeSpan.FromSeconds(1));

        await Assert.That(third.IsUp).IsFalse();
        await Assert.That(talkers.Any(one => one.IsDown)).IsFalse();
    }

    [Test]
    [DisplayName(
        "H4: a client on UDP with nothing to say keeps its place on a full server while the application looks at its ticket"
    )]
    public async Task WaitersStay()
    {
        using var place = new SimPlace(40, options => options with { MaxConnections = 1 });
        var far = wifi with { Delay = TimeSpan.FromMilliseconds(50) };
        var waiting = place.Connect(far);
        waiting.Connection.Append([1]);
        place.Until(() => place.AtServer.Has(ReceivedKind.Message));
        for (var i = 0; i < 60; i++)
        {
            place.Connect(far, change: Small);
            place.Pass(TimeSpan.FromMilliseconds(130));
        }

        await Assert.That(waiting.Connection.Stats.IsOnUdp).IsTrue();
        await Assert.That(place.Server.Stats.TurnedAway).IsGreaterThan(10);
        await Assert.That(waiting.IsDown).IsFalse();
    }

    [Test]
    [DisplayName(
        "S3, H4: on a full server a client that tries UDP in vain has the time for it, however many others come"
    )]
    public async Task TriesUdpInPeace()
    {
        using var place = new SimPlace(40, options => options with { MaxConnections = 1 });
        var trying = place.Connect(wifi with { PassesUdp = false });
        for (var i = 0; i < 30; i++)
        {
            place.Pass(TimeSpan.FromMilliseconds(130));
            place.Connect(wifi, change: Small);
        }

        await Assert.That(trying.Heard.Select(one => one.Kind)).IsEquivalentTo([ReceivedKind.Up]);
    }

    [Test]
    [DisplayName(
        "M6, H4: nobody loses its place on a full server for the time the server stood still, to a newcomer that came meanwhile: $isMeanwhile"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FullWhilePaused(bool isMeanwhile)
    {
        using var place = new SimPlace(
            62,
            options => options with { NotLoggedIn = new GateLimits(4, 4, 4) }
        );
        var trying = Enumerable
            .Range(0, 4)
            .Select(_ => place.Connect(wifi with { PassesUdp = false }))
            .ToList();
        place.Pass(TimeSpan.FromSeconds(1));
        if (isMeanwhile)
            place.Connect(wifi);
        place.Time.Pause(TimeSpan.FromSeconds(5));
        if (!isMeanwhile)
            place.Connect(wifi);
        place.Until(() => trying.TrueForAll(one => one.IsUp || one.IsDown));

        await Assert.That(trying.Count(one => one.IsUp)).IsEqualTo(4);
    }

    [Test]
    [DisplayName(
        "M2, M5: a session on a network that works outlives a device that reports a change every 50 ms for $seconds s, at $delay ms each way"
    )]
    [Arguments(50, 25)]
    [Arguments(500, 90)]
    public async Task ReportsWithoutEnd(int delay, int seconds)
    {
        using var place = new SimPlace(44);
        var client = place.Connect(mobile with { Delay = TimeSpan.FromMilliseconds(delay) });
        place.Until(() => client.IsUp);
        for (var i = 0; i < seconds * 20; i++)
        {
            client.Client.OnNetworkChanged();
            place.Pass(TimeSpan.FromMilliseconds(50));
        }
        var wasDown = client.IsDown;
        place.Pass(TimeSpan.FromSeconds(5));

        await Assert.That(wasDown).IsFalse();
        await Assert
            .That(
                client
                    .Heard.FindLast(one => one.Kind is ReceivedKind.Silent or ReceivedKind.Heard)
                    ?.Kind
            )
            .IsEqualTo(ReceivedKind.Heard);
    }

    [Test]
    [DisplayName(
        "M5: a server waits its 15 s from the last ack of something new, though it came by a path the client had left"
    )]
    public async Task WaitsFromTheLastAck()
    {
        using var place = new SimPlace(45);
        var path = new SimPath { Delay = TimeSpan.FromMilliseconds(650) };
        var client = place.Connect(path);
        place.LogIn(client);
        place.Pass(TimeSpan.FromSeconds(2));
        for (var i = 0; i < 9; i++)
        {
            client.Client.OnNetworkChanged();
            place.Pass(TimeSpan.FromSeconds(i < 8 ? 1 : 0.5));
        }
        client.Device.Path = path with { IsUp = false };
        var took = place.Until(() => place.AtServer.Has(ReceivedKind.Down));

        await Assert.That(took.TotalSeconds).IsGreaterThan(14.7);
    }

    [Test]
    [DisplayName(
        "RFC 9002 §7.8: a link that comes back slower is filled again, though acks take far longer than the round trip it had"
    )]
    public async Task CatchesUp()
    {
        using var place = new SimPlace(47);
        var client = place.Connect(wifi);
        var atServer = place.LogIn(client);
        Talk(10);
        client.Device.Path = wifi with { IsUp = false };
        Talk(2);
        client.Device.Path = wifi with { Delay = TimeSpan.FromMilliseconds(150) };
        Talk(5);

        await Assert.That(atServer.Stats.Unacknowledged).IsLessThan(8_000);

        void Talk(int seconds)
        {
            for (var i = 0; i < seconds * 30; i++)
            {
                atServer.Append(new byte[400]);
                place.Pass(TimeSpan.FromSeconds(1) / 30);
            }
        }
    }

    [Test]
    [DisplayName(
        "M6: a server that stood still for 200 ms reads every ack that came meanwhile before it judges a timer"
    )]
    public async Task ReadsBeforeItJudges()
    {
        using var place = new SimPlace(
            46,
            options => options with { NotLoggedIn = new(512, 512, 512) }
        );
        for (var i = 0; i < 150; i++)
            place.Connect(wifi);
        place.Until(() => place.AtServer.Count(ReceivedKind.Up) == 150);
        for (var i = 0; i < 40; i++)
            Talk();
        Talk(passes: false);
        var before = Sent();
        // Its clients go on, and their acks wait in its socket.
        for (var i = 0; i < 40; i++)
        {
            place.Time.Advance(TimeSpan.FromMilliseconds(5));
            place.Network.Deliver();
            foreach (var client in place.Clients)
                client.Client.Pump();
            place.Network.Deliver();
        }
        place.Server.PumpWorker(0);

        await Assert.That(Sent() - before).IsLessThanOrEqualTo(150);

        long Sent() =>
            place
                .AtServer.Where(one => one.Kind == ReceivedKind.Up)
                .Sum(one => one.Connection.Stats.PacketsSent);

        void Talk(bool passes = true)
        {
            foreach (var one in place.AtServer.Where(one => one.Kind == ReceivedKind.Up))
                one.Connection.Append(new byte[100]);
            place.Server.Flush();
            place.Server.PumpWorker(0);
            if (passes)
                place.Pass(TimeSpan.FromMilliseconds(50));
        }
    }

    [Test]
    [DisplayName("What is flushed to some connections alone leaves at once")]
    public async Task FlushesSome()
    {
        using var place = new SimPlace(24, options => options with { UdpPorts = [] })
        {
            FlushesAll = false,
        };
        var client = place.Connect(wifi);
        var atServer = place.LogIn(client);
        place.Pass(TimeSpan.FromSeconds(1.5));
        atServer.Append([1]);
        place.Server.Flush([atServer]);
        var took = place.Until(() => client.Heard.Has(ReceivedKind.Message));

        await Assert.That(took.TotalMilliseconds).IsLessThan(100);
    }

    [Test]
    [DisplayName(
        "A server keeps nothing of connections that are over, though no more come and its loop never flushes them all"
    )]
    public async Task LetsGo()
    {
        using var place = new SimPlace(24, options => options with { UdpPorts = [] })
        {
            KeepsHeard = false,
            FlushesAll = false,
        };
        var gone = new List<WeakReference>();
        place.OnServer = one =>
        {
            if (one.Kind != ReceivedKind.Up)
                return;
            gone.Add(new WeakReference(one.Connection));
            one.Connection.Append([1]);
            place.Server.Flush([one.Connection]);
        };
        Visit(place);
        GC.Collect();

        await Assert.That(gone.Count).IsEqualTo(3);
        await Assert.That(gone.Count(one => one.IsAlive)).IsEqualTo(0);

        // Apart, or this method's own variables would keep them.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Visit(SimPlace place)
        {
            for (var i = 0; i < 3; i++)
            {
                var client = place.Connect(wifi);
                client.Connection.Append([1]);
                client.Connection.Close(1, CloseMode.Drain);
                place.Until(() => client.IsDown);
                place.Remove(client);
            }
            place.Pass(TimeSpan.FromSeconds(40));
        }
    }

    [Test]
    [DisplayName(
        "Simulated TLS loses what TCP does: the rest of a write whose sender is gone, and a session whose router forgot it"
    )]
    public async Task LosesOnTls()
    {
        using var place = new SimPlace(23, options => options with { UdpPorts = [] });
        var leaving = place.Connect(wifi);
        place.LogIn(leaving).Admit();
        // Until the larger window has come, most of it could not leave.
        place.Pass(TimeSpan.FromMilliseconds(100));
        for (var i = 0; i < 15; i++)
            leaving.Connection.Append(new byte[4_000]);
        leaving.Client.Flush();
        leaving.Client.Pump();
        place.Remove(leaving);
        place.Until(() => place.AtServer.Has(ReceivedKind.Down));
        var arrived = place.AtServer.Count(ReceivedKind.Message);
        var forgotten = place.Connect(wifi);
        place.Until(() => forgotten.IsUp);
        forgotten.Device.Remap();
        place.Pass(TimeSpan.FromSeconds(25));

        await Assert.That(arrived).IsLessThan(15);
        await Assert.That(forgotten.IsDown).IsTrue();
    }

    [Test]
    [DisplayName(
        "On simulated TLS a loss costs time, and after an outage the next try takes as long as TCP lets it"
    )]
    public async Task WaitsOnTls()
    {
        using var place = new SimPlace(24, options => options with { UdpPorts = [] });
        var logins = Enumerable
            .Range(0, 20)
            .Select(_ =>
            {
                var client = place.Connect(wifi with { LossPercent = 30 });
                return place.Until(() => client.IsUp || client.IsDown).TotalSeconds;
            })
            .Order()
            .ToList();
        var client = place.Connect(wifi);
        place.Until(() => client.IsUp);
        client.Device.Path = wifi with { IsUp = false };
        place.Pass(TimeSpan.FromSeconds(9));
        client.Device.Path = wifi;
        place.Pass(TimeSpan.FromSeconds(1));
        var isStillSilent = client.Connection.IsSilent;

        await Assert.That(logins[10]).IsGreaterThan(0.5);
        await Assert.That(isStillSilent).IsTrue();
    }

    [Test]
    [DisplayName(
        "A simulated server is found under its names and its address, and under nothing else"
    )]
    public async Task FoundByName()
    {
        using var place = new SimPlace(27);
        var named = place.Connect(wifi);
        var addressed = place.Connect(wifi, host: place.Server.LocalEndPoint.Address.ToString());
        var astray = place.Connect(wifi, host: "elsewhere");
        place.Pass(TimeSpan.FromSeconds(5));

        await Assert.That(named.IsUp).IsTrue();
        await Assert.That(addressed.IsUp).IsTrue();
        await Assert.That(astray.IsUp).IsFalse();
    }

    [Test]
    [DisplayName(
        "H4: whoever loses its place to a newcomer is counted as turned away and as nothing else, and whoever stays silent as timed out: once up $isUp"
    )]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CountsLogins(bool isUp)
    {
        using var place = new SimPlace(28, options => options with { NotLoggedIn = new(2, 2, 2) });
        for (var i = 1; i <= 2; i++)
        {
            var mute = place.Connect(wifi);
            place.Until(() => place.Server.Stats.Connections == i && mute.IsUp == isUp);
            mute.Device.Path = wifi with { IsUp = false };
            place.Pass(TimeSpan.FromSeconds(2.5));
        }
        var player = place.Connect(wifi);
        place.Until(() => player.IsUp);
        var evicted = place.Server.Stats;
        place.Pass(TimeSpan.FromSeconds(20));
        var late = place.Server.Stats;

        await Assert.That((evicted.TurnedAway, evicted.TimedOut)).IsEqualTo((1L, 0L));
        await Assert.That((late.TurnedAway, late.TimedOut)).IsEqualTo((1L, 1L));
    }

    [Test]
    [DisplayName(
        "A player that falls silent for good is counted as timed out, though others hold every place for what it leaves behind"
    )]
    public async Task CountsBesideAFullGate()
    {
        using var place = new SimPlace(29, options => options with { NotLoggedIn = new(2, 2, 2) });
        var player = place.Connect(wifi);
        place.LogIn(player).Admit();
        for (var i = 0; i < 2; i++)
            place.LogIn(place.Connect(wifi));
        player.Device.Path = wifi with { IsUp = false };
        place.Until(() => place.AtServer.Has(ReceivedKind.Down));

        await Assert.That(place.Server.Stats.TimedOut).IsEqualTo(1);
    }

    [Test]
    [DisplayName(
        "A port that is taken on a simulated network is refused as on a real one: TCP $isTcp"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TakenPort(bool isTcp)
    {
        using var place = new SimPlace(43, options => options with { UdpPorts = [41_877] });
        var options = place.Network.Attach(
            new NetServerOptions
            {
                Listen = isTcp ? place.Server.LocalEndPoint : new(System.Net.IPAddress.Any, 0),
                UdpPorts = [isTcp ? (ushort)0 : (ushort)41_877],
            }
        );

        await Assert
            .That(() => new NetServer(options))
            .Throws<System.Net.Sockets.SocketException>();
    }

    [Test]
    [DisplayName("H4: simulated devices are each on a network of their own")]
    public async Task ManyNetworks()
    {
        using var place = new SimPlace(25);
        for (var i = 0; i < 300; i++)
            place.Connect(wifi);
        place.Until(() => place.Clients.TrueForAll(one => one.IsUp));

        await Assert.That(place.Server.Stats.TurnedAway).IsEqualTo(0);
    }

    [Test]
    [DisplayName("A simulated clock moved on by what it sets off never goes back")]
    public async Task NestedAdvance()
    {
        var time = new SimTime();
        using var timer = time.CreateTimer(
            _ => time.Advance(TimeSpan.FromSeconds(10)),
            null,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan
        );
        time.Advance(TimeSpan.FromSeconds(2));

        await Assert.That(time.GetElapsedTime(0).TotalSeconds).IsEqualTo(11);
    }

    [Test]
    [DisplayName(
        "A simulated server that drains frees its port, and nobody it did not hear is counted"
    )]
    public async Task DrainedPort()
    {
        using var place = new SimPlace(26);
        place.Server.BeginDrain(1, TimeSpan.FromSeconds(1));
        place.Connect(wifi);
        place.Pass(TimeSpan.FromSeconds(3));
        using var next = new NetServer(
            place.Network.Attach(
                new NetServerOptions { Listen = place.Server.LocalEndPoint, UdpPorts = [0] }
            )
        );

        await Assert.That(place.Server.Stats.TurnedAway).IsEqualTo(0);
        await Assert.That(next.IsAccepting).IsTrue();
    }

    [Test]
    [DisplayName(
        "On a simulated network a clock of the caller's own needs no timers and may take long steps, and nobody logs in while the path is down"
    )]
    public async Task OwnClock()
    {
        var hands = new Hands();
        var network = new SimNetwork(27, hands);
        using var server = new NetServer(
            network.Attach(
                new NetServerOptions
                {
                    Listen = new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0),
                    UdpPorts = [0],
                },
                "sim"
            )
        );
        var device = network.AddDevice(wifi with { IsUp = false });
        using var client = new NetClient(network.Attach(new NetClientOptions(), device));
        client.Connect(new NetEndpoint("sim", server.LocalEndPoint.Port), []);
        var kinds = new List<ReceivedKind>();
        Step(0.01, 50);
        var cameEarly = server.Stats.Connections;
        device.Path = wifi;
        Step(0.01, 200);
        device.Path = wifi with { IsUp = false };
        Step(1, 24);

        await Assert.That(cameEarly).IsEqualTo(0);
        await Assert.That(kinds).Contains(ReceivedKind.Up);
        await Assert.That(kinds).Contains(ReceivedKind.Down);

        void Step(double seconds, int times)
        {
            for (var i = 0; i < times; i++)
            {
                hands.Pass(seconds);
                for (var passes = 0; passes < 20; passes++)
                {
                    network.Deliver();
                    server.PumpWorker(0);
                    client.Pump();
                    while (client.TryReceive(out var received))
                        kinds.Add(received.Kind);
                }
            }
        }
    }

    [Test]
    [DisplayName(
        "A simulated client that asks its server again does so at the same moment under a synchronization context or a task scheduler"
    )]
    public async Task RunsUnderAContext()
    {
        var without = LogsInAt(null);
        var under = LogsInAt(new Elsewhere());
        var scheduled = await Task.Factory.StartNew(
            () => LogsInAt(null),
            CancellationToken.None,
            TaskCreationOptions.None,
            new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler
        );

        await Assert.That(under).IsEqualTo(without);
        await Assert.That(scheduled).IsEqualTo(without);

        static TimeSpan LogsInAt(SynchronizationContext? context)
        {
            var before = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                using var place = new SimPlace(41);
                var client = place.Connect(wifi with { IsUp = false });
                place.Pass(TimeSpan.FromMilliseconds(300));
                client.Device.Path = wifi;
                place.LogIn(client);
                return place.Now;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(before);
            }
        }
    }

    [Test]
    [DisplayName(
        "A simulated network that two threads use at once says so to whoever moves it, though what it broke was on the other"
    )]
    public async Task UsedByTwoThreads()
    {
        using var place = new SimPlace(42);
        using var other = new NetClient(
            place.Network.Attach(new NetClientOptions(), place.Network.AddDevice())
        );
        var at = new NetEndpoint("sim", place.Server.LocalEndPoint.Port);
        place.Connect(
            change: options =>
                options with
                {
                    Log = _ =>
                    {
                        var meanwhile = new Thread(() =>
                        {
                            using var turn = other.TakeLoop();
                            other.Connect(at, []);
                        });
                        meanwhile.Start();
                        meanwhile.Join();
                    },
                },
            host: "elsewhere"
        );

        await Assert
            .That(() => place.Pass(TimeSpan.FromSeconds(1)))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("one thread");
    }

    [Test]
    [DisplayName(
        "What a simulated network cannot do as a real one is refused: a server that asks for certificates, and a device of another network"
    )]
    public async Task RefusesToAttach()
    {
        using var certificates = new Links.Certificates();
        using var place = new SimPlace(45);
        var stranger = new SimNetwork(45, place.Time).AddDevice();
        var asking = new NetServerOptions
        {
            Listen = new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0),
            ClientRoots = [certificates.Root],
        };

        await Assert.That(() => place.Network.Attach(asking)).Throws<ArgumentException>();
        await Assert
            .That(() => place.Network.Attach(new NetClientOptions(), stranger))
            .Throws<ArgumentException>();
    }

    sealed class Elsewhere : SynchronizationContext;

    [Test]
    [DisplayName(
        "M6: a simulated client takes the time nobody pumped it for a pause only where it has to guess: $guesses"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task GuessesPauses(bool guesses)
    {
        using var place = new SimPlace(49);
        var client = place.Connect(wifi, guessesPauses: guesses);
        place.LogIn(client);
        client.Device.Path = wifi with { IsUp = false };
        client.Connection.Append([1]);
        place.Pass(TimeSpan.FromSeconds(1));
        place.Time.Advance(TimeSpan.FromSeconds(25));
        client.Client.Pump();
        while (client.Client.TryReceive(out var received))
            client.Heard.Add(Heard.Of(received));

        await Assert.That(client.IsDown).IsEqualTo(!guesses);
    }

    [Test]
    [DisplayName(
        "S5: what a client appends before it is up is sent once it is, UDP passing: $passesUdp"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AppendsEarly(bool passesUdp)
    {
        using var place = new SimPlace(12);
        var client = place.Connect(wifi with { PassesUdp = passesUdp });
        client.Connection.Append([1, 2]);
        client.Client.Flush();
        place.Until(() => place.AtServer.Has(ReceivedKind.Message));
        place.Pass(TimeSpan.FromSeconds(5));

        await Assert.That(place.AtServer.Count(ReceivedKind.Message)).IsEqualTo(1);
        await Assert.That(client.Heard.Has(ReceivedKind.Behind)).IsFalse();
        await Assert.That(client.IsDown).IsFalse();
    }

    [Test]
    [DisplayName(
        "M6: a client that never runs but every 300 ms gets onto UDP and knows its round trip"
    )]
    public async Task AlwaysPumpedRarely()
    {
        using var place = new SimPlace(71);
        var client = place.Connect(wifi, guessesPauses: true);
        PumpRarely(place, client, times: 100);

        await Assert.That(client.Connection.Stats.IsOnUdp).IsTrue();
        await Assert.That(client.Connection.Stats.RoundTrip).IsGreaterThan(TimeSpan.Zero);
    }

    [Test]
    [DisplayName(
        "M6: a client that ran at full speed and then only every 300 ms goes on measuring, UDP passing: $passesUdp"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SlowsDown(bool passesUdp)
    {
        using var place = new SimPlace(72);
        var client = place.Connect(wifi with { PassesUdp = passesUdp }, guessesPauses: true);
        place.LogIn(client);
        place.Pass(TimeSpan.FromSeconds(3));
        var quick = client.Connection.Stats.RoundTrip;
        PumpRarely(place, client, times: 100);

        await Assert.That(quick.TotalMilliseconds).IsBetween(40, 100);
        await Assert.That(client.Connection.Stats.RoundTrip.TotalMilliseconds).IsGreaterThan(150);
    }

    static void PumpRarely(SimPlace place, SimGuest client, int times)
    {
        place.Clients.Remove(client);
        for (; times > 0; times--)
        {
            place.Pass(TimeSpan.FromMilliseconds(300));
            client.Client.Pump();
            while (client.Client.TryReceive(out var received))
                client.Heard.Add(Heard.Of(received));
            client.Client.Flush();
        }
        place.Clients.Add(client);
    }

    [Test]
    [DisplayName(
        "G: a client that was pumped rarely for a while is not behind once it no longer is"
    )]
    public async Task PumpedOftenAgain()
    {
        using var place = new SimPlace(70);
        var client = place.Connect(
            new SimPath { Delay = TimeSpan.FromMilliseconds(300), PassesUdp = false },
            guessesPauses: true
        );
        place.LogIn(client);
        for (var i = 0; i < 40; i++)
        {
            place.Clients.Remove(client);
            place.Pass(TimeSpan.FromSeconds(1));
            place.Clients.Add(client);
            Say();
        }
        client.Heard.Clear();
        for (var i = 0; i < 600; i++)
        {
            Say();
            place.Pass(TimeSpan.FromMilliseconds(100));
        }

        await Assert.That(client.Heard.Has(ReceivedKind.Behind)).IsFalse();

        void Say()
        {
            client.Connection.Append(new byte[20]);
            client.Client.Flush();
            place.Settle();
        }
    }

    [Test]
    [DisplayName("On TLS a path that is down for a moment loses nothing")]
    public async Task Blink()
    {
        using var place = new SimPlace(13, options => options with { UdpPorts = [] });
        var client = place.Connect(wifi);
        place.LogIn(client);
        for (var i = 0; i < 20; i++)
        {
            client.Connection.Append([(byte)i]);
            client.Device.Path = wifi with { IsUp = i % 5 != 2 };
            place.Pass(TimeSpan.FromMilliseconds(50));
        }
        place.Pass(TimeSpan.FromSeconds(1));
        var got = place.AtServer.Where(one => one.Kind == ReceivedKind.Message);

        await Assert
            .That(got.Select(one => (int)one.Bytes[0]))
            .IsEquivalentTo(
                Enumerable.Range(0, 20),
                TUnit.Assertions.Enums.CollectionOrdering.Matching
            );
    }

    [Test]
    [DisplayName("A simulated clock may take steps of any size, and all of them count")]
    public async Task LongSteps()
    {
        using var place = new SimPlace(14);
        var client = place.Connect(wifi);
        place.LogIn(client);
        client.Device.Path = wifi with { IsUp = false };
        for (var i = 0; i < 12; i++)
        {
            place.Time.Advance(TimeSpan.FromSeconds(2));
            place.Settle();
        }

        await Assert.That(client.IsDown).IsTrue();
        await Assert.That(place.AtServer.Has(ReceivedKind.Down)).IsTrue();
    }

    [Test]
    [DisplayName("H4: having said hello frees a place among those shaking hands")]
    public async Task HelloFreesAPlace()
    {
        using var place = new SimPlace(
            8,
            options => options with { Handshaking = new GateLimits(2, 2, 2) }
        );
        for (var i = 0; i < 8; i++)
        {
            var client = place.Connect(wifi);
            place.Until(() => client.IsUp, seconds: 2);
        }

        await Assert.That(place.Server.Stats.NotLoggedIn).IsEqualTo(8);
        await Assert.That(place.Server.Stats.TurnedAway).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "T4, T5: on TLS a goodbye is over in two round trips, and a client that vanishes is Lost at once"
    )]
    public async Task EndsOnTls()
    {
        using var place = new SimPlace(9, options => options with { UdpPorts = [] });
        var polite = place.Connect(wifi);
        place.LogIn(polite);
        polite.Connection.Close(1, CloseMode.Drain);
        var goodbye = place.Until(() => place.Server.Held.Sessions == 0);
        var rude = place.Connect(wifi);
        place.LogIn(rude);
        place.Remove(rude);
        var lost = place.Until(() => place.AtServer.Count(ReceivedKind.Down) == 2);

        await Assert.That(goodbye.TotalMilliseconds).IsLessThan(200);
        await Assert.That(lost.TotalMilliseconds).IsLessThan(200);
        await Assert.That(place.AtServer[^1].Cause).IsEqualTo(DownCause.Lost);
    }

    [Test]
    [DisplayName("A full server hangs up on whoever comes next, and has room once somebody goes")]
    public async Task Full()
    {
        using var place = new SimPlace(11, options => options with { MaxConnections = 1 });
        var first = place.Connect(wifi);
        var atServer = place.LogIn(first);
        var second = place.Connect(wifi);
        place.Until(() => second.Heard.Count > 0);
        var turnedAway = place.Server.Stats.TurnedAway;
        atServer.Close(1, CloseMode.Abort);
        place.Until(() => first.IsDown);
        var waiting = place.Server.Stats.NotLoggedIn;
        var third = place.Connect(wifi);
        place.Until(() => third.IsUp, seconds: 2);

        await Assert.That(second.Heard[0].Cause).IsEqualTo(DownCause.Lost);
        await Assert.That(turnedAway).IsEqualTo(1);
        await Assert.That(waiting).IsEqualTo(0);
    }

    [Test]
    [DisplayName("H4: a full server gives the seat of a stranger gone quiet to whoever comes next")]
    public async Task FullOfStrangers()
    {
        using var place = new SimPlace(19, options => options with { MaxConnections = 2 });
        var player = place.Connect(wifi);
        place.LogIn(player).Admit();
        var stranger = place.Connect(wifi);
        place.LogIn(stranger);
        stranger.Device.Path = wifi with { IsUp = false };
        place.Pass(TimeSpan.FromSeconds(4.5));
        var next = place.Connect(wifi);
        place.Until(() => next.IsUp, seconds: 2);

        await Assert.That(player.IsDown).IsFalse();
        await Assert.That(place.Server.Stats.Connections).IsEqualTo(2);
    }

    [Test]
    [ParallelGroup(RealTime.Group)]
    [DisplayName("E: a client or server that is disposed still reports each connection Down, once")]
    public async Task Disposed()
    {
        using var place = new SimPlace(12);
        var up = place.Connect(wifi);
        var atServer = place.LogIn(up);
        var dialling = place.Connect(wifi);
        up.Client.Dispose();
        dialling.Client.Dispose();
        place.Server.Dispose();
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        place.Server.Park(TimeSpan.FromSeconds(20));
        var parked = System.Diagnostics.Stopwatch.GetElapsedTime(began);
        var isTaken = up.Connection.Append([1]) || atServer.Append([1]);
        place.Settle();

        await Assert.That(parked.TotalSeconds).IsLessThan(10);
        await Assert.That(place.Server.Stats.Connections).IsEqualTo(0);
        await Assert.That(up.Client.IsDrained && dialling.Client.IsDrained).IsTrue();
        await Assert.That(isTaken).IsFalse();
        await Assert.That(up.Connection.IsOpen).IsFalse();
        await Assert.That(up.Heard.Count(ReceivedKind.Down)).IsEqualTo(1);
        await Assert.That(dialling.Heard.Count(ReceivedKind.Down)).IsEqualTo(1);
        await Assert.That(place.AtServer.Count(ReceivedKind.Down)).IsEqualTo(1);
    }

    [Test]
    [DisplayName(
        "M6: a loop so slow that it seems paused between any two pumps still knows a round trip on TLS"
    )]
    public async Task PumpedRarely()
    {
        using var place = new SimPlace(11, options => options with { UdpPorts = [] });
        var client = place.Connect(wifi);
        place.Until(() => client.IsUp);
        for (var i = 0; i < 10; i++)
        {
            place.Time.Pause(TimeSpan.FromSeconds(1));
            place.Settle();
        }

        await Assert.That(client.Connection.Stats.RoundTrip).IsGreaterThan(TimeSpan.Zero);
    }

    [Test]
    [DisplayName(
        "M6: an answer that waited out a pause gives no round trip, neither a short one nor a long one: on UDP $passesUdp"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task PausedAcks(bool passesUdp)
    {
        using var place = new SimPlace(10);
        var client = place.Connect(
            new SimPath { Delay = TimeSpan.FromMilliseconds(100), PassesUdp = passesUdp }
        );
        var atServer = place.LogIn(client);
        for (var i = 0; i < 20; i++)
        {
            place.Pass(TimeSpan.FromMilliseconds(300));
            // Enough packets for an ack that does not wait.
            atServer.Append(new byte[3_000]);
            place.Server.Flush();
            place.Pass(TimeSpan.FromMilliseconds(102));
            place.Time.Pause(TimeSpan.FromSeconds(1));
            place.Settle();
        }

        await Assert.That(atServer.Stats.RoundTrip.TotalMilliseconds).IsBetween(195, 260);
    }

    [Test]
    [DisplayName("Both ends count the same, and find nothing lost where nothing is, UDP: $isOnUdp")]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CountsAgree(bool isOnUdp)
    {
        using var place = new SimPlace(73);
        var client = place.Connect(wifi with { PassesUdp = isOnUdp });
        var server = place.LogIn(client);
        Talk(place, client, server, times: 4_000);
        place.Until(() =>
            (client.Connection.Stats, server.Stats) is var (one, other)
            && (one.BytesSent, one.PacketsSent) == (other.BytesReceived, other.PacketsReceived)
            && (other.BytesSent, other.PacketsSent) == (one.BytesReceived, one.PacketsReceived)
        );
        var stats = server.Stats;

        await Assert.That(stats.BytesReceived).IsGreaterThan(100_000);
        await Assert.That(stats.PacketsReceived > 500).IsEqualTo(isOnUdp);
        await Assert.That(stats.SendRate).IsEqualTo(isOnUdp ? 10 * 1_200 * 25 : 0);
        await Assert.That(stats.LowestRoundTrip.TotalMilliseconds).IsBetween(40, 66);
        await Assert.That(stats.PacketsMissed).IsLessThan(8);
        await Assert.That((stats.PacketsLost, stats.Slowdowns)).IsEqualTo((0L, 0L));
    }

    [Test]
    [DisplayName("What a client loses on its way up, its server knows of within one in a hundred")]
    public async Task MissedAtServer()
    {
        using var place = new SimPlace(74);
        var client = place.Connect(mobile with { LossPercent = 8 });
        var server = place.LogIn(client);
        Talk(place, client, server, times: 4_000);
        var (sent, stats) = (client.Connection.Stats, server.Stats);
        var lost = sent.PacketsSent - stats.PacketsReceived;

        await Assert.That(lost / (double)sent.PacketsSent).IsBetween(0.06, 0.10);
        await Assert
            .That(stats.PacketsMissed / (double)sent.PacketsSent)
            .IsEqualTo(lost / (double)sent.PacketsSent)
            .Within(0.01);
        await Assert.That(sent.Slowdowns).IsBetween(1, sent.PacketsLost);
        await Assert.That(stats.RoundTripVariation).IsGreaterThan(TimeSpan.Zero);
    }

    static void Talk(SimPlace place, SimGuest client, Connection server, int times)
    {
        for (; times > 0; times--)
        {
            client.Connection.Append(new byte[100]);
            server.Append(new byte[500]);
            place.Pass(TimeSpan.FromMilliseconds(30));
        }
    }
}
