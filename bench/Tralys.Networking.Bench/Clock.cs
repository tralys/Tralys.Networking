using System.Diagnostics;

namespace Tralys.Networking.Bench;

static class Clock
{
    // Microseconds, the same in every process of this machine.
    public static long Now => Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1_000_000);
}
