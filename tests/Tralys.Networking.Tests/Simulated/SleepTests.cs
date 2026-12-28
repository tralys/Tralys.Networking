using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Endpoints;

namespace Tralys.Networking.Tests.Simulated;

public class SleepTests
{
    static readonly SimPath wifi = new() { Delay = TimeSpan.FromMilliseconds(20) };

    static SimGuest Connect(SimPlace place, bool passesUdp, TimeProvider? clock = null)
    {
        var client = place.Connect(
            wifi with
            {
                PassesUdp = passesUdp,
            },
            change: options => clock is null ? options : options with { Time = clock },
            guessesPauses: clock is not null
        );
        place.Until(() => client.IsUp && place.AtServer.Has(ReceivedKind.Up));
        place.Pass(TimeSpan.FromSeconds(3));
        return client;
    }

    // Its server goes on, and what arrives meanwhile waits in its sockets.
    static void Sleep(SimPlace place, SimGuest client, double seconds)
    {
        place.Clients.Remove(client);
        place.Pass(TimeSpan.FromSeconds(seconds));
        place.Clients.Add(client);
    }

    static void CutOff(SimPlace place, SimGuest client, double seconds)
    {
        var path = client.Device.Path;
        client.Device.Path = path with { IsUp = false };
        place.Pass(TimeSpan.FromSeconds(seconds));
        client.Device.Path = path;
    }

    [Test]
    [DisplayName(
        "M6: a client that slept for 40 s is Down three seconds after it wakes, whatever had arrived before it slept: on UDP $passesUdp, its clock stood still $standsStill"
    )]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(false, false)]
    public async Task OutlastsItsServer(bool passesUdp, bool standsStill)
    {
        using var place = new SimPlace(50);
        var clock = new DeviceClock(place.Time);
        var client = Connect(place, passesUdp, clock);
        // Its answer is not read before the client wakes.
        client.Connection.Append([1]);
        client.Client.Flush();
        client.Client.Pump();
        Sleep(place, client, 0.1);
        // On TLS the server's goodbye would arrive, however late.
        client.Device.Remap();
        Sleep(place, client, 40);
        if (standsStill)
            clock.Miss(TimeSpan.FromSeconds(40));
        var isLetGo = place.AtServer.Has(ReceivedKind.Down);
        var took = place.Until(() => client.IsDown);

        await Assert.That(isLetGo).IsTrue();
        await Assert.That(took.TotalSeconds).IsBetween(2.9, 3.5);
        await Assert.That(client.Heard[^1].Cause).IsEqualTo(DownCause.Timeout);
    }

    [Test]
    [DisplayName(
        "M6: naps that no answer comes between add up to a sleep longer than the server waits: on UDP $passesUdp"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task NapsAddUp(bool passesUdp)
    {
        using var place = new SimPlace(57);
        var client = Connect(place, passesUdp, new DeviceClock(place.Time));
        var path = client.Device.Path;
        client.Device.Path = path with { IsUp = false };
        for (var nap = 0; nap < 5; nap++)
        {
            Sleep(place, client, 10);
            place.Settle();
        }
        client.Device.Remap();
        client.Device.Path = path;
        var took = place.Until(() => client.IsDown);

        await Assert.That(took.TotalSeconds).IsLessThan(3.5);
    }

    [Test]
    [DisplayName(
        "M6: a client that slept for 40 s goes on when its server answers, and later is as patient as ever: on UDP $passesUdp, $delay ms each way"
    )]
    [Arguments(true, 20)]
    [Arguments(true, 1_800)]
    [Arguments(false, 20)]
    [Arguments(false, 1_800)]
    public async Task SleepsWithItsServer(bool passesUdp, int delay)
    {
        using var place = new SimPlace(51);
        var client = Connect(place, passesUdp);
        client.Device.Path = client.Device.Path with { Delay = TimeSpan.FromMilliseconds(delay) };
        place.Pass(TimeSpan.FromSeconds(60));
        place.Time.Pause(TimeSpan.FromSeconds(40));
        place.Pass(TimeSpan.FromSeconds(20));
        var wasSilent = client.Connection.IsSilent;
        CutOff(place, client, 10);

        await Assert.That(wasSilent).IsFalse();
        await Assert.That(client.Connection.IsSilent).IsTrue();
        await Assert.That(client.IsDown).IsFalse();
    }

    [Test]
    [DisplayName(
        "M6: a client that wakes on another network goes on once its server has answered there, though no ack has come yet"
    )]
    public async Task WakesElsewhere()
    {
        using var place = new SimPlace(52);
        var client = Connect(place, passesUdp: true);
        place.Time.Pause(TimeSpan.FromSeconds(40));
        client.Device.Roam(wifi with { Delay = TimeSpan.FromMilliseconds(800) });
        client.Client.OnNetworkChanged();
        place.Pass(TimeSpan.FromSeconds(10));

        await Assert.That(client.IsDown).IsFalse();
        await Assert.That(client.Connection.IsSilent).IsFalse();
    }

    [Test]
    [DisplayName(
        "M6: a client that slept for $slept s, less than the $limit s its server waits, is as patient as ever: on UDP $passesUdp"
    )]
    [Arguments(true, 5, 15)]
    [Arguments(false, 5, 15)]
    [Arguments(true, 40, 60)]
    [Arguments(false, 40, 60)]
    public async Task Naps(bool passesUdp, int slept, int limit)
    {
        using var place = new SimPlace(
            53,
            options => options with { SilenceLimit = TimeSpan.FromSeconds(limit) }
        );
        var client = Connect(place, passesUdp, new DeviceClock(place.Time));
        Sleep(place, client, slept);
        CutOff(place, client, 5);
        place.Pass(TimeSpan.FromSeconds(5));

        await Assert.That(client.IsDown || place.AtServer.Has(ReceivedKind.Down)).IsFalse();
        await Assert.That(client.Connection.IsSilent).IsFalse();
    }

    [Test]
    [DisplayName(
        "M6: an answer that waited while a client napped for 5 s gives no round trip, though its clock stood still: on UDP $passesUdp"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task WaitedThroughANap(bool passesUdp)
    {
        using var place = new SimPlace(59);
        var clock = new DeviceClock(place.Time);
        var client = Connect(place, passesUdp, clock);
        client.Connection.Append([1]);
        client.Client.Flush();
        client.Client.Pump();
        Sleep(place, client, 5);
        clock.Miss(TimeSpan.FromSeconds(5));
        place.Pass(TimeSpan.FromSeconds(5));

        await Assert
            .That(client.Connection.Stats.LowestRoundTrip.TotalMilliseconds)
            .IsBetween(39, 60);
    }

    [Test]
    [DisplayName(
        "M5, M6: a process held for most of the ten minutes its server allows, as by a debugger, loses no session, goes on within a second, and does not pass for a long round trip: the server's $isServer, on UDP $passesUdp"
    )]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(false, false)]
    public async Task IsHeld(bool isServer, bool passesUdp)
    {
        using var place = new SimPlace(
            58,
            options => options with { SilenceLimit = TimeSpan.FromMinutes(10) },
            guessesPauses: true
        );
        var client = Connect(place, passesUdp, place.Time);
        place.ServerRuns = !isServer;
        if (isServer)
            place.Pass(TimeSpan.FromSeconds(595));
        else
            Sleep(place, client, 595);
        place.ServerRuns = true;
        client.Connection.Append([1]);
        var atServer = place.AtServer[0].Connection;
        atServer.Append([2]);
        var other = isServer ? client.Connection : atServer;
        var longest = TimeSpan.Zero;
        for (var end = place.Now + TimeSpan.FromSeconds(1); place.Now < end; place.Step())
            longest = other.Stats.RoundTrip > longest ? other.Stats.RoundTrip : longest;

        await Assert.That(client.Heard.Has(ReceivedKind.Message)).IsTrue();
        await Assert.That(place.AtServer.Has(ReceivedKind.Message)).IsTrue();
        await Assert.That(client.IsDown || place.AtServer.Has(ReceivedKind.Down)).IsFalse();
        await Assert.That(client.Connection.IsSilent).IsFalse();
        await Assert.That(longest.TotalMilliseconds).IsBetween(40, 100);
    }

    [Test]
    [DisplayName(
        "M6: a sleep that its server has answered since counts no more, though the network fails right after"
    )]
    public async Task HeardSinceItWoke()
    {
        using var place = new SimPlace(56);
        var client = Connect(place, passesUdp: true, new DeviceClock(place.Time));
        Sleep(place, client, 13.5);
        place.Pass(TimeSpan.FromSeconds(0.2));
        CutOff(place, client, 10);

        await Assert.That(client.Connection.IsSilent).IsTrue();
        await Assert.That(client.IsDown).IsFalse();
    }

    [Test]
    [DisplayName(
        "M6: a client paused between any two passes goes on for as long as its server answers, and through an outage: on UDP $passesUdp"
    )]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RunsRarely(bool passesUdp)
    {
        using var place = new SimPlace(54);
        var client = Connect(place, passesUdp);
        Run(80);
        var path = client.Device.Path;
        client.Device.Path = path with { IsUp = false };
        Run(20);

        await Assert.That(client.Connection.IsSilent).IsTrue();
        await Assert.That(client.IsDown).IsFalse();

        void Run(int passes)
        {
            for (var i = 0; i < passes; i++)
            {
                place.Time.Pause(TimeSpan.FromMilliseconds(500));
                place.Settle();
            }
        }
    }

    [Test]
    [DisplayName(
        "M6: a calendar set a day on or back ends nothing, not even in a silence that is over a second later, and the next sleep is noticed all the same"
    )]
    public async Task CalendarIsSet()
    {
        using var place = new SimPlace(55);
        var clock = new DeviceClock(place.Time);
        var client = Connect(place, passesUdp: true, clock);
        foreach (var days in (int[])[1, -1])
        {
            var path = client.Device.Path;
            client.Device.Path = path with { IsUp = false };
            place.Until(() => client.Connection.IsSilent);
            clock.Set(TimeSpan.FromDays(days));
            place.Pass(TimeSpan.FromSeconds(1));
            client.Device.Path = path;
            place.Pass(TimeSpan.FromSeconds(5));
        }
        var wasDown = client.IsDown;
        Sleep(place, client, 40);
        var took = place.Until(() => client.IsDown);

        await Assert.That(wasDown).IsFalse();
        await Assert.That(took.TotalSeconds).IsLessThan(3.5);
    }

    // It does not say when the device slept, and may have stood still meanwhile, as Linux's does.
    sealed class DeviceClock(SimTime time) : TimeProvider
    {
        TimeSpan missed;
        TimeSpan setBy;

        public override long TimestampFrequency => time.TimestampFrequency;

        public void Miss(TimeSpan sleep) => missed += sleep;

        public void Set(TimeSpan by) => setBy += by;

        public override long GetTimestamp() => time.GetTimestamp() - missed.Ticks;

        public override DateTimeOffset GetUtcNow() => time.GetUtcNow() + setBy;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        ) => time.CreateTimer(callback, state, dueTime, period);
    }
}
