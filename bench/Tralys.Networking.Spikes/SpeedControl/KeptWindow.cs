using Tralys.Networking.Spikes.Engine;

namespace Tralys.Networking.Spikes.SpeedControl;

abstract class KeptWindow
{
    const int Most = 64 * SpikeEngine.Datagram;
    const long BytesPerSecond = 400_000;
    protected const int History = 100;

    readonly (long Order, long SentAt, bool Lost, long LostAt)[] recent = new (
        long,
        long,
        bool,
        long
    )[History];
    int next;

    protected int LostOfLast { get; private set; }
    protected virtual int Least => 20 * SpikeEngine.Datagram;

    // As first measured: a packet counts from when it is sent, its fate known or not.
    protected virtual bool CountsOnlySettled => false;

    public virtual void Reset(long now)
    {
        Array.Fill(recent, (-1, 0, false, 0));
        LostOfLast = 0;
    }

    public void OnSent(long order)
    {
        if (!CountsOnlySettled)
            Enter(order, 0, lostAt: null);
    }

    public virtual void OnAck(ReadOnlySpan<Settled> acked, long now)
    {
        if (CountsOnlySettled)
            foreach (var packet in acked)
                Enter(packet.Order, packet.Time, lostAt: null);
    }

    public virtual void OnLost(ReadOnlySpan<Settled> lost, long now)
    {
        foreach (var packet in lost)
        {
            if (CountsOnlySettled)
            {
                Enter(packet.Order, packet.Time, now);
                continue;
            }
            var at = Find(packet.Order);
            if (at < 0 || recent[at].Lost)
                continue;
            recent[at] = (packet.Order, packet.Time, true, now);
            LostOfLast++;
        }
    }

    public virtual void OnFound(long order)
    {
        var at = Find(order);
        if (at < 0 || !recent[at].Lost)
            return;
        recent[at].Lost = false;
        LostOfLast--;
    }

    void Enter(long order, long sentAt, long? lostAt)
    {
        if (recent[next].Lost)
            LostOfLast--;
        if (lostAt is not null)
            LostOfLast++;
        recent[next] = (order, sentAt, lostAt is not null, lostAt ?? 0);
        next = (next + 1) % History;
    }

    int Find(long order)
    {
        for (var i = 0; i < History; i++)
            if (recent[i].Order == order)
                return i;
        return -1;
    }

    protected long SentAt(long order) =>
        Find(order) is >= 0 and var at ? recent[at].SentAt : Clock.Never;

    // The newest first.
    protected IEnumerable<(long SentAt, long LostAt)> Losses()
    {
        for (var back = 1; back <= History; back++)
            if (recent[(next - back + History) % History] is { Lost: true } fate)
                yield return (fate.SentAt, fate.LostAt);
    }

    // How many of the last 100 sent after `since` and not after `until` were lost, leaving out the stretch of this length that lost most.
    protected int LostOutside(long stretch, long since, long until, out int sent)
    {
        sent = History;
        if (stretch == 0)
            return LostOfLast;
        sent = 0;
        Span<long> times = stackalloc long[History];
        var count = 0;
        foreach (var (_, sentAt, lost, _) in recent)
        {
            if (sentAt <= since || sentAt > until)
                continue;
            sent++;
            if (lost)
                times[count++] = sentAt;
        }
        times = times[..count];
        times.Sort();
        var worst = 0;
        for (int from = 0, to = 0; to < count; to++)
        {
            while (times[to] - times[from] > stretch)
                from++;
            worst = Math.Max(worst, to - from + 1);
        }
        return count - worst;
    }

    public abstract void OnRoundTrip(long sample, long smoothed, long now);

    public abstract long Floor(long now);

    public virtual bool IsTrying => false;

    // Asked at a loss, while the window holds the sender back.
    public virtual bool TryFaster(double window, long now) => false;

    // True once all that a trial takes is under way.
    public virtual bool HasSentTrial(long now) => false;

    protected long FloorFor(long lowest) =>
        Math.Min(Most, Math.Max(Least, BytesPerSecond * lowest / Clock.Second));
}

sealed class NearLowest(int lossLimit, long span) : KeptWindow
{
    readonly Queue<(long At, long Sample)> samples = new();
    long smoothed;

    public override void Reset(long now)
    {
        base.Reset(now);
        samples.Clear();
    }

    public override void OnRoundTrip(long sample, long smoothed, long now)
    {
        this.smoothed = smoothed;
        samples.Enqueue((now, sample));
        while (samples.Peek().At < now - (10 * Clock.Second))
            samples.Dequeue();
    }

    public override long Floor(long now)
    {
        if (LostOfLast > lossLimit || samples.Count == 0)
            return 0;
        var since = now - Math.Max(2 * smoothed, span);
        var lowest = Clock.Never;
        var recent = Clock.Never;
        foreach (var (at, sample) in samples)
        {
            lowest = Math.Min(lowest, sample);
            if (at >= since)
                recent = Math.Min(recent, sample);
        }
        if (recent == Clock.Never)
            recent = lowest;
        return recent > (lowest * 1.1) + (5 * Clock.Millisecond) ? 0 : FloorFor(lowest);
    }
}
