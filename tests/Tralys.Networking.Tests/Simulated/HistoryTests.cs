using Tralys.Networking.Boundary;
using Tralys.Networking.Endpoints;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Endpoints;

namespace Tralys.Networking.Tests.Simulated;

public class HistoryTests
{
    static readonly SimPath wifi = new() { Delay = TimeSpan.FromMilliseconds(20) };

    readonly Hands hands = new();
    readonly RunningClock clock;
    readonly History history;

    public HistoryTests()
    {
        clock = new RunningClock(hands, () => TimeSpan.Zero);
        history = new History(clock);
    }

    void Note(Decision what)
    {
        hands.Pass(1);
        clock.Advance(0);
        history.Note(what);
    }

    [Test]
    [DisplayName(
        "A history counts what alternates for hours in two lines, and keeps the login and the latest however often the other side falls silent"
    )]
    public async Task Folds()
    {
        Note(Decision.UdpUnanswered);
        Note(Decision.UpOnLink);
        for (var i = 0; i < 1_000; i++)
        {
            Note(Decision.CutForLoss);
            Note(Decision.CutUndone);
        }
        var (lines, times) = (history.Count, history[2].Times);
        for (var i = 0; i < 50; i++)
        {
            Note(Decision.Silent);
            Note(Decision.Heard);
        }
        var kept = Enumerable.Range(0, history.Count).Select(i => history[i]).ToList();

        await Assert.That(lines).IsEqualTo(4);
        await Assert.That(times).IsEqualTo((ushort)1_000);
        await Assert
            .That((kept[0].What, kept[1].What, kept[^2].What, kept[^1].What))
            .IsEqualTo(
                (Decision.UdpUnanswered, Decision.UpOnLink, Decision.Silent, Decision.Heard)
            );
        await Assert.That(kept.Count + history.LeftOut).IsEqualTo(104);
        await Assert.That(kept.Select(entry => entry.At)).IsInOrder();
    }

    [Test]
    [DisplayName("Nothing is noted any more once the loop may read the history")]
    public async Task IsLeftAlone()
    {
        Note(Decision.Silent);
        history.End<Hardware>();
        Note(Decision.Silent);
        Note(Decision.Heard);

        await Assert.That((history.Count, history[0].Times)).IsEqualTo((1, (ushort)1));
    }

    [Test]
    [DisplayName("Noting a decision allocates nothing")]
    public async Task AllocatesNothing()
    {
        var perCall = Allocations.PerCall(() =>
        {
            history.Note(Decision.Silent);
            history.Note(Decision.Blocked);
            history.Note(Decision.Heard);
        });

        await Assert.That(perCall).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "The history of a client whose network is gone for good says when it fell silent, that it looked for a path and found none, and why it ended"
    )]
    public async Task Vanished()
    {
        using var place = new SimPlace(35);
        var client = place.Connect(wifi);
        place.LogIn(client);
        place.Pass(TimeSpan.FromSeconds(1));
        client.Device.Path = wifi with { IsUp = false };
        var untilSilent = place.Until(() => client.Connection.IsSilent);
        var untilDown = place.Until(() => client.IsDown);
        var lines = client.Heard[^1].History.Split('\n');
        var silent = lines.Single(line => line.EndsWith(" silent", StringComparison.Ordinal));

        await Assert.That(untilSilent.TotalSeconds).IsLessThan(4);
        await Assert
            .That(double.Parse(silent.Split(" s ")[0]))
            .IsEqualTo(-untilDown.TotalSeconds)
            .Within(0.02);
        await Assert.That(lines.Any(line => line.Contains("up on UDP"))).IsTrue();
        await Assert.That(lines.Any(line => line.Contains("opened a socket on IPv4"))).IsTrue();
        await Assert.That(lines.Any(line => line.Contains("moved"))).IsFalse();
        await Assert.That(lines[^1]).Contains(nameof(NetReason.SilentTooLong));
    }

    [Test]
    [DisplayName(
        "Both ends' histories say that a client is on TLS because UDP did not get through"
    )]
    public async Task StaysOnTls()
    {
        using var place = new SimPlace(36);
        var client = place.Connect(wifi with { PassesUdp = false });
        place.LogIn(client);
        client.Connection.Close(5, CloseMode.Abort);
        place.Until(() => client.IsDown && place.AtServer.Has(ReceivedKind.Down));

        await Assert.That(client.Heard[^1].History).Contains("nothing answered on UDP");
        await Assert.That(place.AtServer[^1].History).Contains("never answered on UDP");
        await Assert.That(client.Heard[^1].History).Contains("this side closed it, reason 5");
        await Assert.That(place.AtServer[^1].History).Contains("other side closed it, reason 5");
    }

    [Test]
    [DisplayName(
        "A server's history says of a client that had to make room for a newcomer that it did, not that its login took too long"
    )]
    public async Task MadeRoom()
    {
        using var place = new SimPlace(38, options => options with { NotLoggedIn = new(1, 1, 1) });
        var mute = place.Connect(wifi);
        place.LogIn(mute);
        mute.Device.Path = wifi with { IsUp = false };
        place.Pass(TimeSpan.FromSeconds(5));
        place.LogIn(place.Connect(wifi));
        var told = place.AtServer.Single(one => one.Kind == ReceivedKind.Down).History;

        await Assert.That(told).Contains("made room for a newcomer");
        await Assert.That(told).DoesNotContain("took too long");
    }

    [Test]
    [DisplayName(
        "A server's history tells a client that came back from another address from one whose router only changed the port"
    )]
    public async Task Follows()
    {
        using var place = new SimPlace(37);
        var client = place.Connect(wifi);
        var atServer = place.LogIn(client);
        client.Device.Remap();
        client.Connection.Append([1]);
        place.Until(() => place.AtServer.Has(ReceivedKind.AddressChanged));
        atServer.Close(5, CloseMode.Abort);
        place.Until(() => place.AtServer.Has(ReceivedKind.Down));
        var remapped = place.AtServer[^1].History;

        var roamer = place.Connect(wifi);
        atServer = place.LogIn(roamer);
        place.AtServer.Clear();
        roamer.Device.Roam();
        place.Until(() => place.AtServer.Has(ReceivedKind.AddressChanged));
        atServer.Close(5, CloseMode.Abort);
        place.Until(() => roamer.IsDown && place.AtServer.Has(ReceivedKind.Down));

        await Assert.That(remapped).Contains("another port");
        await Assert.That(remapped).DoesNotContain("on IPv4");
        await Assert.That(place.AtServer[^1].History).Contains("another address, on IPv4");
        await Assert.That(roamer.Heard[^1].History).Contains("moved to a socket on IPv4");
    }
}
