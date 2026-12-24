using Tralys.Networking.Spikes.Engine;
using Tralys.Networking.Spikes.SpeedControl;

namespace Tralys.Networking.Spikes.Workers;

static class WorkerReport
{
    const double Limit = 0.70;
    const double Tolerance = 0.05;

    public static void Run(
        Crowd crowd,
        int seconds,
        IReadOnlyList<int> counts,
        IReadOnlyList<bool> offloads
    )
    {
        Console.WriteLine(
            $"{crowd.Connections} connections at {crowd.BytesPerSecond / 1000} KB/s, round trip "
                + $"{crowd.RoundTrip / Clock.Millisecond} ms, {crowd.Loss:P0} lost each way, {seconds} s (pass: every worker under {Limit:P0}, and players get what they are sent)"
        );
        Console.WriteLine(
            $"{"", -14}{"busiest", 9}{"cpu", 7}{"thread", 8}{"out/s", 9}{"acks/s", 9}{"us each", 9}{"a call", 8}"
                + $"{"KB/s each", 11}{"refused", 9}{"dropped", 9}{"drain p99", 11}{"overruns", 10}"
        );
        foreach (var offload in offloads)
        {
            foreach (var workers in counts)
            {
                var reading = new WorkerSpike(crowd, workers, offload).Run(seconds);
                GC.Collect();
                var busiest = reading.Workers.Max(w => w.Busy);
                var datagrams = reading.Workers.Sum(w => w.Datagrams);
                long[] drains = [.. reading.Workers.SelectMany(w => w.Drains)];
                var each = reading.Delivered / reading.Seconds / crowd.Connections;
                var verdict =
                    reading.Refused > 0 || each < crowd.BytesPerSecond * (1 - Tolerance)
                        ? "  players not served"
                    : Math.Max(busiest, reading.Workers.Max(w => w.CpuBusy)) < Limit ? "  pass"
                    : "";
                Console.WriteLine(
                    $"{workers + (offload ? " offload" : " plain"), -14}{busiest, 9:P0}{reading.Workers.Max(w => w.CpuBusy), 7:P0}"
                        + $"{reading.Workers.Max(w => w.ThreadBusy), 8:P0}{reading.DatagramsPerSecond, 9:0}{reading.AcksPerSecond, 9:0}"
                        + $"{reading.Workers.Sum(w => w.Busy) * reading.Seconds * 1e6 / datagrams, 9:0.00}"
                        + $"{datagrams / (double)reading.Workers.Sum(w => w.SendCalls), 8:0.0}"
                        + $"{each / 1000, 11:0}{reading.Refused, 9}{reading.Dropped, 9}"
                        + $"{Measure.Percentile(drains, 0.99) / Clock.Millisecond, 8:0.0} ms{reading.Workers.Sum(w => w.Overruns), 10}{verdict}"
                );
            }
        }
    }
}
