using System.Diagnostics;

namespace Tralys.Networking.Spikes.Engine;

static class Clock
{
    public const long Millisecond = 1_000;
    public const long Second = 1_000_000;
    public const long Never = long.MaxValue / 4;

    static readonly double perTick = 1_000_000.0 / Stopwatch.Frequency;
    static readonly long origin = Stopwatch.GetTimestamp();

    public static long Now => (long)((Stopwatch.GetTimestamp() - origin) * perTick);
}
