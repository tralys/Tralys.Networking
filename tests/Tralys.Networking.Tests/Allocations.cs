namespace Tralys.Networking.Tests;

static class Allocations
{
    const int FirstRound = 256;
    const int LastRound = 65_536;
    const int CleanCalls = 10_000;

    // What a body holds grows to its size over its first calls. Those are counted, not timed, since on a busy machine they may take any time.
    public static long PerCall(Action body)
    {
        var clean = 0;
        for (var round = FirstRound; ; round *= 2)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < round; i++)
                body();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            clean = allocated == 0 ? clean + round : 0;
            if (clean >= CleanCalls)
                return 0;
            if (allocated > 0 && round >= LastRound)
                return Math.Max(1, allocated / round);
        }
    }
}
