using Tralys.Networking.Spikes.Engine;

namespace Tralys.Networking.Spikes.SpeedControl;

interface ICase<out T>
{
    long Until { get; }

    Func<T> Place(INetwork network, Candidate candidate, ulong seed);
}

sealed record BurstCase(long RoundTrip, double Loss, long Jitter, int Seconds = 1)
    : ICase<List<long>>
{
    const long At = 10 * Clock.Second;

    long Ends => At + (Seconds * Clock.Second);
    public long Until => Ends + (6 * Clock.Second);

    public Func<List<long>> Place(INetwork network, Candidate candidate, ulong seed)
    {
        var load = new CrowdLoad(28_000, 154_000, At, 1, Ends + (3 * Clock.Second), Seconds);
        var lane = new Lane(candidate.Create(), load, seed, 1 << 20, 0);
        network.Add(lane, new Path(RoundTrip, Loss, Jitter), null, seed + 1_000_003);
        return () => lane.Waits(At, Ends, Until);
    }
}

// Lost packets have nothing to do with how many are sent.
sealed record LossyCase(long RoundTrip, double Loss, long Load) : ICase<List<long>>
{
    const long Ends = 40 * Clock.Second;
    public long Until => Ends + (6 * Clock.Second);

    public Func<List<long>> Place(INetwork network, Candidate candidate, ulong seed)
    {
        var load = new CrowdLoad(Load, Load, 0, 0, Ends);
        var lane = new Lane(candidate.Create(), load, seed, 1 << 23, 0);
        network.Add(lane, new Path(RoundTrip, Loss), null, seed + 1_000_003);
        return () => lane.Waits(5 * Clock.Second, Ends, Until);
    }
}

sealed record FadeCase(long RoundTrip, long Fade, double Loss) : ICase<List<long>>
{
    const long At = 10 * Clock.Second;
    const int Seconds = 10;
    const long Ends = At + (Seconds * Clock.Second);
    public long Until => Ends + (6 * Clock.Second);

    public Func<List<long>> Place(INetwork network, Candidate candidate, ulong seed)
    {
        var load = new CrowdLoad(28_000, 154_000, At, 1, Ends + (3 * Clock.Second), Seconds);
        var lane = new Lane(candidate.Create(), load, seed, 1 << 21, 0);
        var link = new FadingLink(Fade, 2 * Clock.Second, 0.8, seed + 7_000_003);
        network.Add(lane, new Path(RoundTrip, Loss), link, seed + 1_000_003);
        return () => lane.Waits(At, Ends, Until);
    }
}

sealed record ReorderCase(long RoundTrip, long Jitter, double Late, bool Unordered)
    : ICase<List<long>>
{
    const long At = 10 * Clock.Second;
    const long Ends = At + Clock.Second;
    public long Until => Ends + (6 * Clock.Second);

    public Func<List<long>> Place(INetwork network, Candidate candidate, ulong seed)
    {
        var load = new CrowdLoad(28_000, 154_000, At, 1, Ends + (3 * Clock.Second));
        var lane = new Lane(candidate.Create(), load, seed, 1 << 20, 0);
        var path = new Path(RoundTrip, 0.01, Jitter, Late, 20 * Clock.Millisecond, Unordered);
        network.Add(lane, path, null, seed + 1_000_003);
        return () => lane.Waits(At, Ends, Until);
    }
}

sealed record PolicedCase(long Rate, long Depth, long RoundTrip, int Players, long Load)
    : ICase<(long Dropped, long Offered, long Delivered)>
{
    const long From = 8 * Clock.Second;
    public long Until => 34 * Clock.Second;

    public Func<(long Dropped, long Offered, long Delivered)> Place(
        INetwork network,
        Candidate candidate,
        ulong seed
    )
    {
        var link = new PolicedLink(Rate, Depth);
        var lanes = new Lane[Players];
        for (var i = 0; i < Players; i++)
        {
            var own = (seed * 100) + (ulong)i;
            lanes[i] = new Lane(
                candidate.Create(),
                new CrowdLoad(Load, Load, 0, 0, Until),
                own,
                1 << 22,
                0
            );
            network.Add(lanes[i], new Path(RoundTrip), link, own + 1_000_003);
        }
        var before = (Dropped: 0L, Offered: 0L, Delivered: 0L);
        network.At(
            From,
            Seat.Link,
            () => before = (link.Dropped, link.Offered, lanes.Sum(l => l.Client.Received))
        );
        return () =>
            (
                link.Dropped - before.Dropped,
                link.Offered - before.Offered,
                lanes.Sum(l => l.Client.Received) - before.Delivered
            );
    }
}

sealed record SharedCase(long Rate, long RoundTrip, double Buffer, long Jitter = 0, long Load = 0)
    : ICase<(long Ours, long Tcp)>
{
    public long Until => 60 * Clock.Second;

    public Func<(long Ours, long Tcp)> Place(INetwork network, Candidate candidate, ulong seed)
    {
        var depth = Math.Max((long)(Rate * RoundTrip / Clock.Second * Buffer), 7_200);
        var link = new QueuedLink(Rate, depth);
        var rng = new Rng(seed);
        Lane Join(Candidate which, ulong own, ILoad load)
        {
            var lane = new Lane(which.Create(), load, own, 1 << 21, rng.Below(2 * Clock.Second));
            network.Add(lane, new Path(RoundTrip, 0, Jitter), link, own + 1_000_003);
            return lane;
        }
        var ours = Join(
            candidate,
            seed,
            Load > 0 ? new CrowdLoad(Load, Load, 0, 0, Clock.Never) : new GreedyLoad()
        );
        var tcp = Join(Candidate.Tcp, seed + 9_999, new GreedyLoad());
        var before = (Ours: 0L, Tcp: 0L);
        network.At(
            8 * Clock.Second,
            Seat.Link,
            () => before = (ours.Client.Received, tcp.Client.Received)
        );
        return () => (ours.Client.Received - before.Ours, tcp.Client.Received - before.Tcp);
    }
}

sealed record NarrowedCase(long Rate, long RoundTrip, double Buffer)
    : ICase<(long Dropped, long Offered, long Waited)>
{
    public const long Load = 154_000;
    const long At = 8 * Clock.Second;
    public long Until => At + (10 * Clock.Second);

    public Func<(long Dropped, long Offered, long Waited)> Place(
        INetwork network,
        Candidate candidate,
        ulong seed
    )
    {
        var link = new QueuedLink(1_000_000, 100_000);
        var load = new CrowdLoad(Load, Load, 0, 0, Until);
        var lane = new Lane(candidate.Create(), load, seed, 1 << 22, 0);
        network.Add(lane, new Path(RoundTrip), link, seed + 1_000_003);
        var before = (Dropped: 0L, Offered: 0L, Waited: 0L);
        network.At(
            At,
            Seat.Link,
            () =>
            {
                var room = Math.Max((long)(Rate * RoundTrip / Clock.Second * Buffer), 7_200);
                link.Change(Rate, room, network.Now);
                before = (link.Dropped, link.Offered, link.WaitOfAll);
            }
        );
        return () =>
            (
                link.Dropped - before.Dropped,
                link.Offered - before.Offered,
                link.WaitOfAll - before.Waited
            );
    }
}

enum Change
{
    Address,

    None,
}

sealed record ChangeCase(Change Change, long Load, int Players = 1) : ICase<List<long>>
{
    const long At = 8 * Clock.Second;
    const long RoundTrip = 100 * Clock.Millisecond;
    public long Until => At + (16 * Clock.Second);

    public Func<List<long>> Place(INetwork network, Candidate candidate, ulong seed)
    {
        var rate = Change == Change.None ? Load * Players * 5 / 4 : 1_000_000;
        var link = new QueuedLink(rate, rate);
        var lanes = new Lane[Players];
        for (var i = 0; i < Players; i++)
        {
            var own = (seed * 100) + (ulong)i;
            var lane = lanes[i] = new Lane(
                candidate.Create(),
                new CrowdLoad(Load, Load, 0, 0, Until - (4 * Clock.Second)),
                own,
                1 << 22,
                0
            );
            network.Add(lane, new Path(RoundTrip, 0.002), link, own + 1_000_003);
            if (Change == Change.Address)
                network.At(At, Seat.Server, () => lane.Server.Move(network.Now));
        }
        if (Change == Change.Address)
        {
            network.At(At - RoundTrip, Seat.Link, () => link.Cut = true);
            network.At(At, Seat.Link, () => link.Cut = false);
        }
        return () =>
            [.. lanes.SelectMany(l => l.Waits(At - RoundTrip, At + (10 * Clock.Second), Until))];
    }
}
