using System.Collections.Concurrent;
using Tralys.Networking.Spikes.Engine;

namespace Tralys.Networking.Spikes.SpeedControl;

interface ILink
{
    long? Pass(int bytes, long now);
}

sealed class QueuedLink(long rate, long buffer) : ILink
{
    long rate = rate;
    long buffer = buffer;
    long freeAt;

    public bool Cut { get; set; }
    public long Dropped { get; private set; }
    public long Offered { get; private set; }
    public long WaitOfAll { get; private set; }

    public void Change(long newRate, long newBuffer, long now)
    {
        var waiting = Math.Max(0, freeAt - now) * rate / Clock.Second;
        rate = newRate;
        buffer = newBuffer;
        freeAt = now + (waiting * Clock.Second / newRate);
    }

    public long? Pass(int bytes, long now)
    {
        var waits = Math.Max(0, freeAt - now);
        Offered++;
        if (Cut || (waits * rate / Clock.Second) + bytes > buffer)
        {
            Dropped++;
            return null;
        }
        WaitOfAll += waits;
        freeAt = Math.Max(freeAt, now) + ((bytes + 28) * Clock.Second / rate);
        return freeAt;
    }
}

sealed class PolicedLink(long rate, long depth) : ILink
{
    double tokens = depth;
    long at;

    public long Dropped { get; private set; }
    public long Offered { get; private set; }

    public long? Pass(int bytes, long now)
    {
        tokens = Math.Min(depth, tokens + ((now - at) * (double)rate / Clock.Second));
        at = now;
        Offered++;
        if (tokens < bytes + 28)
        {
            Dropped++;
            return null;
        }
        tokens -= bytes + 28;
        return now;
    }
}

sealed class FadingLink(long fade, long every, double loss, ulong seed) : ILink
{
    readonly Rng rng = new(seed);
    long nextAt;

    public long? Pass(int bytes, long now)
    {
        if (now >= nextAt + fade)
            nextAt = now + (every / 2) + rng.Below(every);
        return now >= nextAt && rng.Chance(loss) ? null : now;
    }
}

readonly record struct Path(
    long RoundTrip,
    double Loss = 0,
    long Jitter = 0,
    double Late = 0,
    long LateBy = 0,
    bool Unordered = false
)
{
    public long OneWay => RoundTrip / 2;
}

interface ILoad
{
    int Bytes(long now, long unsent);
}

sealed class CrowdLoad(
    long steady,
    long peak,
    long burstAt,
    int bursts,
    long until,
    int seconds = 1
) : ILoad
{
    double owed;
    bool loggedIn;

    public int Bytes(long now, long unsent)
    {
        if (now >= until)
            return 0;
        var since = now - burstAt;
        var period = Math.Max(6, seconds) * Clock.Second;
        var hot = since >= 0 && since % period < seconds * Clock.Second && since / period < bursts;
        owed += (hot ? peak : steady) * (double)Lane.FlushEvery / Clock.Second;
        var whole = (int)(owed / Lane.MessageBytes) * Lane.MessageBytes;
        owed -= whole;
        if (loggedIn)
            return whole;
        loggedIn = true;
        return whole + 60_000;
    }
}

sealed class GreedyLoad : ILoad
{
    public int Bytes(long now, long unsent) => (int)Math.Max(0, 150_000 - unsent);
}

sealed class Lane
{
    public const long FlushEvery = 52_632;
    public const int MessageBytes = 100;

    readonly ConcurrentQueue<(long End, long At)> waiting = new();
    readonly ILoad load;
    readonly Rng rng;
    readonly SpikeEngine[] ends;

    public Lane(Controller controller, ILoad load, ulong seed, int buffer, long start)
    {
        this.load = load;
        Id = new Rng(~seed).Next();
        rng = new Rng(seed);
        ends =
        [
            new SpikeEngine(Id, controller, buffer, 4096, start),
            new SpikeEngine(Id, new Cubic(1 << 20), 1 << 14, 4096, start),
        ];
        FirstFlush = start + rng.Below(FlushEvery);
    }

    public ulong Id { get; }
    public long FirstFlush { get; }

    public List<(long At, long Took)> Latencies { get; } = [];

    public SpikeEngine Server => ends[0];
    public SpikeEngine Client => ends[1];

    public SpikeEngine this[int side] => ends[side];

    public void AppendServer(long now)
    {
        var bytes = load.Bytes(now, Server.Unsent);
        while (bytes > 0)
        {
            var length = Math.Min(bytes, MessageBytes);
            if (!Server.Ring.Append(Pattern.At(Server.Ring.Tail, length)))
                break;
            bytes -= length;
            waiting.Enqueue((Server.Ring.Tail, now));
        }
        Server.Ring.Publish();
        Server.Flush();
    }

    public bool AppendClient()
    {
        if (!rng.Chance(0.5))
            return false;
        Client.Ring.Append(Pattern.At(Client.Ring.Tail, 21));
        Client.Ring.Publish();
        Client.Flush();
        return true;
    }

    public List<long> Waits(long from, long to, long end)
    {
        List<long> waits = [];
        foreach (var (at, took) in Latencies)
            if (at >= from && at < to)
                waits.Add(took);
        foreach (var (_, at) in waiting)
            if (at >= from && at < to)
                waits.Add(end - at);
        return waits;
    }

    public void Arrived(long now)
    {
        while (waiting.TryPeek(out var message) && message.End <= Client.Received)
        {
            waiting.TryDequeue(out _);
            Latencies.Add((message.At, now - message.At));
        }
    }
}

enum Seat
{
    Server,
    Client,
    Link,
}

interface INetwork
{
    long Now { get; }

    void Add(Lane lane, Path path, ILink? link, ulong seed);

    void At(long when, Seat seat, Action call);
}

sealed class Simulation : INetwork
{
    readonly record struct Event(
        Kind Kind,
        int Lane,
        int Side,
        int Buffer,
        int Length,
        Action? Call
    );

    enum Kind
    {
        Flush,
        Packet,
        Wake,
        Call,
    }

    sealed record Joined(Lane Lane, Path Path, ILink? Link, Rng Faults)
    {
        public long[] LastArrival { get; } = new long[2];
        public long[] WakeAt { get; } = [Clock.Never, Clock.Never];
    }

    readonly PriorityQueue<Event, (long At, long Serial)> events = new();
    readonly List<Joined> lanes = [];
    readonly List<byte[]> buffers = [];
    readonly Stack<int> free = new();
    long serial;

    public long Now { get; private set; }

    public void Add(Lane lane, Path path, ILink? link, ulong seed)
    {
        lanes.Add(new Joined(lane, path, link, new Rng(seed)));
        Schedule(lane.FirstFlush, new Event(Kind.Flush, lanes.Count - 1, 0, 0, 0, null));
    }

    public void At(long when, Seat seat, Action call) =>
        Schedule(when, new Event(Kind.Call, 0, 0, 0, 0, call));

    public void Run(long until)
    {
        while (events.TryPeek(out var next, out var key) && key.At <= until)
        {
            events.Dequeue();
            Now = key.At;
            switch (next.Kind)
            {
                case Kind.Flush:
                    var joined = lanes[next.Lane];
                    joined.Lane.AppendServer(Now);
                    Pump(next.Lane, 0);
                    if (joined.Lane.AppendClient())
                        Pump(next.Lane, 1);
                    Schedule(Now + Lane.FlushEvery, next);
                    break;
                case Kind.Packet:
                    lanes[next.Lane]
                        .Lane[next.Side]
                        .OnPacket(
                            Now,
                            buffers[next.Buffer].AsSpan(0, next.Length - SpikeEngine.Tag)
                        );
                    free.Push(next.Buffer);
                    if (next.Side == 1)
                        lanes[next.Lane].Lane.Arrived(Now);
                    Pump(next.Lane, next.Side);
                    break;
                case Kind.Wake:
                    if (lanes[next.Lane].WakeAt[next.Side] != Now)
                        break;
                    lanes[next.Lane].WakeAt[next.Side] = Clock.Never;
                    Pump(next.Lane, next.Side);
                    break;
                case Kind.Call:
                    next.Call?.Invoke();
                    break;
            }
        }
        Now = Math.Max(Now, until);
    }

    void Pump(int index, int side)
    {
        var joined = lanes[index];
        var engine = joined.Lane[side];
        if (engine.Deadline(Now) <= Now)
            engine.OnDeadline(Now);
        while (true)
        {
            var buffer = Rent();
            var length = engine.Write(Now, buffers[buffer]);
            if (length == 0 || !Send(joined, index, side, buffer, length))
                free.Push(buffer);
            if (length == 0)
                break;
        }
        var at = Math.Max(engine.Deadline(Now), Now + 1);
        if (at == joined.WakeAt[side])
            return;
        joined.WakeAt[side] = at;
        Schedule(at, new Event(Kind.Wake, index, side, 0, 0, null));
    }

    bool Send(Joined joined, int index, int side, int buffer, int length)
    {
        if (joined.Faults.Chance(joined.Path.Loss))
            return false;
        var leaves = side == 0 && joined.Link is { } link ? link.Pass(length, Now) : Now;
        if (leaves is not { } at)
            return false;
        at += joined.Path.OneWay + joined.Faults.Below(joined.Path.Jitter + 1);
        if (!joined.Path.Unordered)
            at = joined.LastArrival[side] = Math.Max(at, joined.LastArrival[side]);
        if (joined.Path.Late > 0 && joined.Faults.Chance(joined.Path.Late))
            at += joined.Path.LateBy;
        Schedule(at, new Event(Kind.Packet, index, 1 - side, buffer, length, null));
        return true;
    }

    int Rent()
    {
        if (free.TryPop(out var buffer))
            return buffer;
        buffers.Add(new byte[SpikeEngine.Datagram]);
        return buffers.Count - 1;
    }

    void Schedule(long at, Event next) => events.Enqueue(next, (at, serial++));
}
