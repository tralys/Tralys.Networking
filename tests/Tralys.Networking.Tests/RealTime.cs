namespace Tralys.Networking.Tests;

// Beside tests that take every core, one that waits on sockets or the machine's clock runs out of time.
static class RealTime
{
    public const string Group = nameof(RealTime);

    public static bool FallsAsleep(this Thread thread)
    {
        while (thread.IsAlive)
        {
            if (thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin))
                return true;
            Thread.Yield();
        }
        return false;
    }
}
