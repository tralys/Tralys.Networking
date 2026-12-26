using Tralys.Networking.Testing;

namespace Tralys.Networking.Tests.Speed;

interface ILink
{
    // When the packet leaves the link, or null when it is dropped.
    long? Pass(int bytes, long now);
}

sealed class QueuedLink(long bytesPerSecond, long buffer) : ILink
{
    const int Overhead = 28;
    long freeAt;

    public long? Pass(int bytes, long now)
    {
        var queued = Math.Max(0, freeAt - now) * bytesPerSecond / Micros.Second;
        if (queued + bytes > buffer)
            return null;
        freeAt = Math.Max(freeAt, now) + ((bytes + Overhead) * Micros.Second / bytesPerSecond);
        return freeAt;
    }
}

// A router that keeps its queue short: the longer packets wait there, the more of them it drops, at random.
sealed class EarlyDroppingLink(long bytesPerSecond, long target, SimRandom rng) : ILink
{
    const int Overhead = 28;
    const long Every = 15 * Micros.Millisecond;
    long freeAt;
    long judgedAt;
    double share;

    public long? Pass(int bytes, long now)
    {
        var waits = Math.Max(0, freeAt - now);
        if (now - judgedAt > Every)
        {
            var step = 0.02 * (waits - target) / target * Math.Max(share, 0.05);
            (share, judgedAt) = (Math.Clamp(share + step, 0, 0.5), now);
        }
        if (rng.Below(10_000) < share * 10_000)
            return null;
        freeAt = Math.Max(freeAt, now) + ((bytes + Overhead) * Micros.Second / bytesPerSecond);
        return freeAt;
    }
}

sealed class PolicedLink(long bytesPerSecond, long depth) : ILink
{
    const int Overhead = 28;
    double tokens = depth;
    long at;

    public long Dropped { get; private set; }
    public long Offered { get; private set; }

    public void Forget() => Dropped = Offered = 0;

    public long? Pass(int bytes, long now)
    {
        tokens = Math.Min(depth, tokens + ((now - at) * (double)bytesPerSecond / Micros.Second));
        at = now;
        Offered++;
        if (tokens < bytes + Overhead)
        {
            Dropped++;
            return null;
        }
        tokens -= bytes + Overhead;
        return now;
    }
}

sealed class FadingLink(long fade, SimRandom rng) : ILink
{
    const long Every = 2 * Micros.Second;
    long nextAt;

    public long? Pass(int bytes, long now)
    {
        if (now >= nextAt + fade)
            nextAt = now + (Every / 2) + rng.Below((int)Every);
        return now >= nextAt && rng.Chance(80) ? null : now;
    }
}

// Someone else's download fills the queue ahead of us, and then nothing passes for a while.
sealed class TroubledLink(long queuedFrom, long queued, long darkFrom, long darkUntil) : ILink
{
    public long? Pass(int size, long now) =>
        now >= darkFrom && now < darkUntil ? null
        : now >= queuedFrom ? now + queued
        : now;
}

sealed class LossyMoment(long from, long until, int percent, SimRandom rng) : ILink
{
    public long? Pass(int size, long now) =>
        now >= from && now < until && rng.Chance(percent) ? null : now;
}
