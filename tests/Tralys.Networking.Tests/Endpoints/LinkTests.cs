using System.Net;
using Tralys.Networking.Endpoints;

namespace Tralys.Networking.Tests.Endpoints;

// A server whose clients misbehave on TLS, once the handshake is behind them.
[ParallelGroup(RealTime.Group)]
public class LinkTests
{
    static ScriptedLink Enter(RealPlace place, int host = 1, bool offersUdp = false)
    {
        var link = new ScriptedLink();
        var address = NetAddress.From(new IPEndPoint(new IPAddress([10, 0, 0, (byte)host]), 1));
        var admission =
            place.Server.Door.TryEnter(address, evict: () => { }, hasSpoken: true)
            ?? throw new InvalidOperationException("no place");
        place.Server.Door.Accept(new Accepted(link, admission, OffersUdp: offersUdp));
        return link;
    }

    static (RealPlace Place, ScriptedLink Link, Connection Connection) LoggedIn()
    {
        var place = new RealPlace(options => options with { UdpPorts = [] });
        var link = Enter(place);
        link.SayHello();
        link.SayParameters();
        place.Until(() => place.AtServer.Has(ReceivedKind.Up));
        var connection = place.AtServer[0].Connection;
        connection.Admit();
        return (place, link, connection);
    }

    [Test]
    [DisplayName("C1: a client that takes no bytes but goes on talking is $what all the same")]
    [Arguments("closed", false)]
    [Arguments("drained", true)]
    public async Task Stuck(string what, bool isDrain)
    {
        var (place, link, connection) = LoggedIn();
        using var _ = place;
        link.TakesBytes = false;
        connection.Append(new byte[1_000]);
        place.Server.Flush();
        place.Step();
        if (isDrain)
            place.Server.BeginDrain(5, TimeSpan.FromMilliseconds(300));
        else
            connection.Close(5, CloseMode.Abort);
        var asked = 0;
        place.Until(() =>
        {
            link.Ping(asked++);
            return place.AtServer.Has(ReceivedKind.Down) && (!isDrain || place.Server.IsDrained);
        });

        await Assert.That(place.AtServer[^1].Reason).IsEqualTo(5U);
        await Assert.That(asked).IsGreaterThan(1);
    }

    [Test]
    [DisplayName(
        "S9: a Welcome's keys are gone from the bytes the link was given once they are written"
    )]
    public async Task WipesKeys()
    {
        using var place = new RealPlace();
        var link = Enter(place, offersUdp: true);
        link.SayHello();
        place.Until(() => link.Written.Count > 0);
        place.Step();
        var (there, was) = link.Written[0];

        await Assert
            .That(was.Length)
            .IsGreaterThan(2 * Tralys.Networking.Packets.PacketSecret.Size);
        await Assert.That(there.Span.ContainsAnyExcept((byte)0)).IsFalse();
    }

    [Test]
    [DisplayName(
        "S9: a Welcome's keys are gone too when the server is before its client has taken them"
    )]
    public async Task WipesUnwrittenKeys()
    {
        ScriptedLink link;
        using (var place = new RealPlace())
        {
            link = Enter(place, offersUdp: true);
            link.TakesBytes = false;
            link.SayHello();
            place.Until(() => link.Written.Count > 0);
        }

        await Assert.That(link.Written[0].There.Span.ContainsAnyExcept((byte)0)).IsFalse();
    }

    [Test]
    [DisplayName("H4: one that never stops talking has to take turns with everybody else")]
    public async Task TakesTurns()
    {
        using var place = new RealPlace(options => options with { UdpPorts = [] });
        var link = Enter(place);
        link.TalksWithoutEnd = true;
        place.Server.PumpWorker(0);
        var inOnePass = link.Reads;
        var (_, heard, _) = place.Connect();
        place.Until(() => heard.Has(ReceivedKind.Up));

        await Assert.That(inOnePass).IsBetween(1, 8);
    }

    [Test]
    [DisplayName(
        "H4: whoever makes room for another is gone at once, and counts no more: said hello $saysHello"
    )]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MakesRoom(bool saysHello)
    {
        var time = new Hands();
        using var place = new RealPlace(options =>
            options with
            {
                UdpPorts = [],
                NotLoggedIn = new GateLimits(2, 2, 2),
                Time = time,
            }
        );
        var links = new List<ScriptedLink>();
        for (var i = 1; i <= 5; i++)
        {
            links.Add(Enter(place, i));
            if (saysHello)
                links[^1].SayHello();
            for (var step = 0; step < 3; step++)
                place.Step();
            // Twice this is longer than anybody with nothing to say may keep a place that is wanted.
            for (var step = 0; step < 11; step++)
            {
                time.Pass(0.2);
                place.Step();
            }
        }

        await Assert
            .That(links.Select(link => link.IsLetGo))
            .IsEquivalentTo(
                [true, true, true, false, false],
                TUnit.Assertions.Enums.CollectionOrdering.Matching
            );
        await Assert.That(place.Server.Stats.Connections).IsEqualTo(2);
    }

    [Test]
    [DisplayName(
        "H4: whoever loses its place before a worker has looked at it is counted, and let go of"
    )]
    public async Task EvictedEarly()
    {
        var time = new Hands();
        using var place = new RealPlace(options =>
            options with
            {
                UdpPorts = [],
                NotLoggedIn = new GateLimits(2, 2, 2),
                Time = time,
            }
        );
        var links = new List<ScriptedLink>();
        for (var i = 1; i <= 5; i++)
        {
            links.Add(Enter(place, i));
            time.Pass(5);
        }
        for (var step = 0; step < 3; step++)
            place.Step();

        await Assert.That(links.Count(link => link.IsLetGo)).IsEqualTo(3);
        await Assert.That(place.Server.Stats.TurnedAway).IsEqualTo(3);
    }
}
