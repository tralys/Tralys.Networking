using Tralys.Networking.Paths;
using Tralys.Networking.Testing;

namespace Tralys.Networking.Tests.Engine;

public class DialledPathTests
{
    const long Second = Micros.Second;

    readonly CountedSockets sockets = new();
    readonly SilenceMeter silence = new(0, givesUpAfter: 20 * Second);

    ClientPaths Paths(long? dialsFrom = null) =>
        new(
            sockets,
            new HeldIds(End.Numbered(End.FirstIds)),
            silence,
            0,
            false,
            new SimRandom(1).Fill,
            dialsFrom
        );

    static long Asked(ClientPaths paths, long now) =>
        paths.TryTake(0, now, out var packet) && packet.Challenge is { } challenge
            ? challenge
            : throw new InvalidOperationException("nothing was asked");

    [Test]
    [DisplayName(
        "S2: an ack that comes before the answer to a dial's challenge does not end the dial"
    )]
    public async Task HeardWhileDialling()
    {
        var paths = Paths(dialsFrom: 0);
        var challenge = Asked(paths, 0);
        paths.OnHeard();
        var isAsking = paths.Deadline(0) < Micros.Never;
        var answered = paths.OnAnswer(challenge, 0, 40 * Micros.Millisecond);

        await Assert.That(isAsking).IsTrue();
        await Assert.That(answered?.IsFirst).IsTrue();
    }

    [Test]
    [DisplayName(
        "S3: a server that has heard our answer does not end the dial before it has answered ours"
    )]
    public async Task HeardBeforeAnswered()
    {
        var paths = Paths(dialsFrom: 0);
        var challenge = Asked(paths, 0);
        paths.OnAnswerHeard();
        var isEarly = paths.TryEndDial();
        paths.OnAnswer(challenge, 0, 40 * Micros.Millisecond);

        await Assert.That(isEarly).IsFalse();
        await Assert.That(paths.TryEndDial()).IsTrue();
    }

    [Test]
    [DisplayName("M2: a socket opened when no id is left for it is closed at once")]
    public async Task WithoutIds()
    {
        var paths = new ClientPaths(
            sockets,
            new HeldIds(End.Numbered(1)),
            silence,
            0,
            false,
            new SimRandom(1).Fill
        );
        paths.OnSilent(0);

        await Assert.That(sockets.Opened).IsGreaterThan(0);
        await Assert.That(sockets.Kept).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "M2: the next path is tried 8 s after a win at the latest, however late the answer came"
    )]
    public async Task LateWin()
    {
        var paths = Paths();
        paths.OnSilent(0);
        paths.OnAnswer(Asked(paths, 0), 0, 6 * Second);

        await Assert.That(paths.Deadline(6 * Second)).IsEqualTo(14 * Second);
    }

    [Test]
    [DisplayName("M2: a device that flaps while its path still answers opens one socket a second")]
    public async Task Flaps()
    {
        var paths = Paths();
        for (var now = 0L; now < Second; now += 100 * Micros.Millisecond)
        {
            silence.Declare(now);
            paths.OnSilent(now);
            silence.OnHeard(now);
            paths.OnHeard();
        }
        silence.Declare(Second - 1);
        paths.OnSilent(Second - 1);
        var early = sockets.Opened;
        var next = paths.Deadline(0);
        paths.OnTime(0, Second);

        await Assert.That(early).IsEqualTo(1);
        await Assert.That(next).IsEqualTo(Second);
        await Assert.That(sockets.Opened).IsEqualTo(2);
    }

    [Test]
    [DisplayName(
        "M2: after a search of ten minutes that has three ids left, a report opens a socket at once and has it ask every 250 ms, and one a second later leaves the last ids alone"
    )]
    public async Task ReportWithFewIds()
    {
        const long hour = 3_600 * Second;
        var patient = new SilenceMeter(0, givesUpAfter: hour);
        var paths = new ClientPaths(
            sockets,
            new HeldIds(End.Numbered(1, 2, 3, 4, 5)),
            patient,
            0,
            false,
            new SimRandom(1).Fill
        );
        patient.Declare(0);
        paths.OnSilent(0);
        Asked(paths, 0);
        paths.OnTime(0, 599 * Second);
        Asked(paths, 599 * Second);
        var before = sockets.Kept;
        paths.OnSilent(600 * Second);
        var atOnce = sockets.Kept - before;
        Asked(paths, 600 * Second);
        var asksAgain = paths.Deadline(0) - (600 * Second);
        paths.OnSilent(601 * Second);
        var later = sockets.Kept - before;

        await Assert.That((before, atOnce, later)).IsEqualTo((2, 1, 1));
        await Assert.That(asksAgain).IsEqualTo(250 * Micros.Millisecond);
    }

    [Test]
    [DisplayName(
        "M2: a device that flaps every second, and gets no new ids though acks still come for 30 s, still has one for the network it settles on"
    )]
    public async Task FlapsWithoutNewIds()
    {
        var paths = Paths();
        silence.Declare(0);
        paths.OnSilent(0);
        for (var now = 0L; now < 30 * Second; now += Second)
        {
            silence.OnHeardElsewhere(now);
            paths.OnSilent(now);
            paths.OnTime(0, now);
        }
        var before = sockets.Kept;
        paths.OnSilent(30 * Second);
        for (var now = 30 * Second; now < 45 * Second; now += Second)
            paths.OnTime(0, now);

        await Assert.That(sockets.Kept).IsGreaterThan(before);
    }
}
