using System.Runtime.InteropServices;

namespace Tralys.Networking.Spikes.Workers;

static partial class Native
{
    const int ThreadCpuClock = 3;
    const int NoSuchThread = 3;

    [StructLayout(LayoutKind.Sequential)]
    struct TimeSpec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [LibraryImport("libc", EntryPoint = "clock_gettime")]
    private static partial int ClockGetTime(int clock, out TimeSpec time);

    [LibraryImport("libc", EntryPoint = "sched_setaffinity", SetLastError = true)]
    private static unsafe partial int SetAffinity(int thread, nint size, ulong* mask);

    // Leaves out softirq time, which on loopback is most of a send.
    public static long ThreadTime()
    {
        _ = ClockGetTime(ThreadCpuClock, out var time);
        return (time.Seconds * 1_000_000) + (time.Nanoseconds / 1_000);
    }

    public static void PinTo(int cpu) => Hold(0, 1UL << cpu);

    // The runtime's own threads are older than Main and inherit nothing from it. Later threads and processes do.
    public static void KeepProcessOff(int firstCpu, int count)
    {
        var cpus = ~(((1UL << count) - 1) << firstCpu);
        Hold(0, cpus);
        foreach (var task in Directory.EnumerateDirectories("/proc/self/task"))
            Hold(int.Parse(Path.GetFileName(task)), cpus);
    }

    static unsafe void Hold(int thread, ulong cpus)
    {
        if (SetAffinity(thread, sizeof(ulong), &cpus) == 0)
            return;
        var error = Marshal.GetLastPInvokeError();
        if (error != NoSuchThread)
            throw new InvalidOperationException($"cannot run on cpus {cpus:x}: {error}");
    }

    public static (long Busy, long Interrupts, long Total) CpuTicks(int cpu)
    {
        foreach (var line in File.ReadLines("/proc/stat"))
        {
            if (!line.StartsWith($"cpu{cpu} ", StringComparison.Ordinal))
                continue;
            var ticks = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Skip(1)
                .Take(8)
                .Select(long.Parse)
                .ToArray();
            var total = ticks.Sum();
            return (total - ticks[3] - ticks[4], ticks[5] + ticks[6], total);
        }
        throw new InvalidOperationException($"no cpu {cpu} in /proc/stat");
    }

    public static long Drops(IReadOnlyCollection<int> ports)
    {
        var dropped = 0L;
        foreach (var line in File.ReadLines("/proc/net/udp").Skip(1))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (ports.Contains(Convert.ToInt32(fields[1].Split(':')[1], 16)))
                dropped += long.Parse(fields[^1]);
        }
        return dropped;
    }
}
