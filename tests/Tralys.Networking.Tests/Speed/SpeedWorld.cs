using System.Buffers.Binary;
using Tralys.Networking.Speed;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Engine;
using Tralys.Networking.Tests.Roaming;

namespace Tralys.Networking.Tests.Speed;

sealed record Travel(
    long RoundTrip,
    int LossPercent = 0,
    long Jitter = 0,
    int LatePercent = 0,
    bool KeepsOrder = true
);

// One server streaming to one client. Each message carries the time it was appended, so its wait is known when it arrives.
sealed class Stream
{
    const long LateBy = 20 * Micros.Millisecond;
    const int MessageBytes = 98;
    public const long FlushEvery = 52_632;

    readonly SimClock clock;
    readonly Travel travel;
    readonly ILink? link;
    readonly SimRandom rng;
    readonly End[] ends;
    readonly long[] lastArrival = new long[2];
    readonly SimClock.Alarm[] alarms;
    readonly Queue<long> waiting = new();
    readonly Func<long, long, int> load;

    // What a login sends at once. It opens the window as a real session would.
    double owed = 60_000;

    public Stream(
        SimClock clock,
        SpeedControl speed,
        Travel travel,
        ILink? link,
        ulong seed,
        Func<long, long, int> load
    )
    {
        (this.clock, this.travel, this.link, this.load) = (clock, travel, link, load);
        rng = new SimRandom(seed);
        ends =
        [
            new End(
                new EndSetup(IsServer: true)
                {
                    Speed = speed,
                    Seed = seed * 2,
                    Slots = 512,
                }
            ),
            new End(
                new EndSetup(IsServer: false)
                {
                    Speed = new Cubic(),
                    Seed = (seed * 2) + 1,
                    Slots = 512,
                }
            ),
        ];
        alarms = [new(clock, () => Wake(0)), new(clock, () => Wake(1))];
        clock.After(rng.Below((int)FlushEvery), Flush);
    }

    public List<(long At, long Took)> Waits { get; } = [];
    public long Delivered { get; private set; }
    public long CaughtUpAt { get; private set; }
    public int TimesBehind => ends[0].Events.Count(kind => kind == ReceivedKind.Behind);

    public List<long> WaitsBetween(long from, long to)
    {
        var waits = Waits
            .Where(wait => wait.At >= from && wait.At < to)
            .Select(wait => wait.Took)
            .ToList();
        waits.AddRange(waiting.Where(at => at >= from && at < to).Select(at => clock.Now - at));
        return waits;
    }

    void Flush()
    {
        var now = clock.Now;
        owed += load(now, ends[0].Unconfirmed);
        var message = new byte[MessageBytes];
        for (; owed >= MessageBytes; owed -= MessageBytes)
        {
            BinaryPrimitives.WriteInt64LittleEndian(message, now);
            if (!ends[0].Append(message))
                throw new InvalidOperationException("the stream overflowed");
            waiting.Enqueue(now);
        }
        Serve(0);
        if (rng.Chance(50))
        {
            ends[1].Append(new byte[20]);
            Serve(1);
        }
        clock.After(FlushEvery, Flush);
    }

    void Serve(int at)
    {
        var (end, now) = (ends[at], clock.Now);
        var known = end.Events.Count;
        end.Receive(now);
        if (at == 0 && end.Events[known..].Contains(ReceivedKind.CaughtUp))
            CaughtUpAt = now;
        while (end.Received.TryDequeue(out var message))
            if (at == 1)
            {
                var appendedAt = BinaryPrimitives.ReadInt64LittleEndian(message);
                Waits.Add((appendedAt, now - appendedAt));
                waiting.Dequeue();
                Delivered += message.Length;
            }
        while (true)
        {
            while (end.Write(now) is { } packet)
                Carry(at, packet);
            var next = end.Core.Deadline(now);
            if (next <= now)
            {
                end.Core.OnDeadline(now);
                continue;
            }
            alarms[at].Set(next);
            return;
        }
    }

    void Wake(int at)
    {
        ends[at].Core.OnDeadline(clock.Now);
        Serve(at);
    }

    void Carry(int from, byte[] packet)
    {
        if (rng.Chance(travel.LossPercent))
            return;
        var leaves =
            from == 0 && link is not null ? link.Pass(packet.Length, clock.Now) : clock.Now;
        if (leaves is not { } at)
            return;
        at += (travel.RoundTrip / 2) + rng.Below((int)travel.Jitter + 1);
        if (travel.KeepsOrder)
            at = lastArrival[from] = Math.Max(at, lastArrival[from]);
        if (rng.Chance(travel.LatePercent))
            at += LateBy;
        clock.At(
            at,
            () =>
            {
                ends[1 - from].Core.OnPacket(packet, default, clock.Now);
                Serve(1 - from);
            }
        );
    }
}
