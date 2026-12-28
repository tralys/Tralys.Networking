using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Endpoints;

namespace Tralys.Networking.Tests.Simulated;

// A path with a rate, as a simulated network has it and as a bad network lays it before one.
public class LineTests
{
    static readonly SimPath slow = new()
    {
        Delay = TimeSpan.FromMilliseconds(20),
        BytesPerSecond = 100_000,
    };

    static SimGuest Connect(SimPlace place, BadNetwork? bad, SimPath path) =>
        bad is null ? place.Connect(path) : place.Connect(change: bad.Attach);

    static BadNetwork? Bad(bool isBad, SimPath path) => isBad ? new BadNetwork(path) : null;

    [Test]
    [DisplayName(
        "A path passes as many bytes a second as it says, each way by itself: UDP $passesUdp, on a bad network $isBad"
    )]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public async Task KeepsRate(bool passesUdp, bool isBad)
    {
        using var place = new SimPlace(70);
        var path = slow with { PassesUdp = passesUdp };
        var client = Connect(place, Bad(isBad, path), path);
        var server = place.LogIn(client);
        server.Admit();
        for (var i = 0; i < 30; i++)
        {
            server.Append(new byte[10_000]);
            client.Connection.Append(new byte[10_000]);
        }
        var began = place.Now;
        var (down, up) = (TimeSpan.Zero, TimeSpan.Zero);
        place.Until(() =>
        {
            if (down == default && client.Heard.Count(ReceivedKind.Message) == 30)
                down = place.Now - began;
            if (up == default && place.AtServer.Count(ReceivedKind.Message) == 30)
                up = place.Now - began;
            return down != default && up != default;
        });

        await Assert.That(down.TotalSeconds).IsBetween(2.9, 4);
        await Assert.That(up.TotalSeconds).IsBetween(2.9, 4);
    }

    [Test]
    [DisplayName("A line whose rate goes up and down is looked at no more often for it")]
    public async Task LooksOnce()
    {
        var (now, path) = (0L, slow);
        var due = new PriorityQueue<Action, long>();
        var line = new SimLine(() => now, (at, look) => due.Enqueue(look, at), () => path, new(1));
        for (var i = 0; i < 100; i++)
            line.Enter(1_000, _ => { });
        var looks = 0;
        for (; due.TryDequeue(out var look, out var at); looks++)
        {
            now = at;
            look();
            if (looks >= 50)
                continue;
            path = slow with { BytesPerSecond = 100_000 * (1 + (looks % 2)) };
            line.Look();
        }

        await Assert.That(looks).IsBetween(100, 200);
    }

    [Test]
    [DisplayName(
        "What waits for its turn leaves at once when the path gets fast: on a bad network $isBad"
    )]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Quickens(bool isBad)
    {
        using var place = new SimPlace(73);
        var path = slow with { PassesUdp = false };
        var bad = Bad(isBad, path);
        var client = Connect(place, bad, path);
        var server = place.LogIn(client);
        SetPath(path with { BytesPerSecond = 100 });
        server.Append(new byte[5_000]);
        place.Pass(TimeSpan.FromSeconds(1));
        SetPath(path with { BytesPerSecond = null });
        var took = place.Until(() => client.Heard.Has(ReceivedKind.Message));

        await Assert.That(took.TotalSeconds).IsLessThan(0.03);

        void SetPath(SimPath next)
        {
            if (bad is null)
                client.Device.Path = next;
            else
                bad.Path = next;
        }
    }

    [Test]
    [DisplayName("A path that changes all the time passes no less for it")]
    public async Task ChangesAllTheTime()
    {
        using var place = new SimPlace(74);
        var client = place.Connect(slow);
        var server = place.LogIn(client);
        server.Append(new byte[50_000]);
        var changes = 0;
        var took = place.Until(() =>
        {
            client.Device.Path = slow with { BytesPerSecond = 100_000 + (++changes % 2) };
            return client.Heard.Has(ReceivedKind.Message);
        });

        await Assert.That(took.TotalSeconds).IsLessThan(1);
    }

    [Test]
    [DisplayName(
        "What a client sends on TLS waits on a path only as far as its queue holds, so a short one keeps the round trip short: on a bad network $isBad"
    )]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HoldsTlsBack(bool isBad)
    {
        using var place = new SimPlace(75);
        var path = slow with { PassesUdp = false, QueueBytes = 10_000 };
        var client = Connect(place, Bad(isBad, path), path);
        place.LogIn(client).Admit();
        for (var i = 0; i < 8; i++)
            client.Connection.Append(new byte[50_000]);
        place.Pass(TimeSpan.FromSeconds(3));

        await Assert.That(client.Connection.Stats.RoundTrip.TotalSeconds).IsBetween(0.1, 0.6);
    }

    [Test]
    [DisplayName("What finds no room where it waits for its turn is lost, and no more than that")]
    [Arguments(3_000, true)]
    [Arguments(1 << 20, false)]
    public async Task Overfills(int queue, bool loses)
    {
        using var place = new SimPlace(72);
        var client = place.Connect(slow with { QueueBytes = queue });
        var server = place.LogIn(client);
        server.Admit();
        server.Append(new byte[200_000]);
        place.Until(() => client.Heard.Has(ReceivedKind.Message));

        await Assert.That(server.Stats.PacketsLost > 0).IsEqualTo(loses);
    }
}
