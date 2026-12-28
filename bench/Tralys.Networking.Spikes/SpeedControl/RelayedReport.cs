using Tralys.Networking.Spikes.Engine;

namespace Tralys.Networking.Spikes.SpeedControl;

sealed class RelayedReport(int scale)
{
    const long Ms = Clock.Millisecond;

    public void Run(IReadOnlyCollection<string> only)
    {
        Candidate[] candidates = [Candidate.Plain, Candidate.SixOfHundred, Candidate.Chosen];
        bool Wants(string part) => only.Count == 0 || only.Contains(part);
        var pauses = 0L;

        if (Wants("burst"))
        {
            var read = Together(SimulatedReport.BurstCases, candidates, 60 * scale, ref pauses);
            SimulatedReport.Table(
                "Relay: burst p99, ms (pass: under 250)",
                SimulatedReport.BurstCases.Select(c => $"{c.RoundTrip / Ms}ms 0-{c.Jitter / Ms}"),
                candidates,
                (candidate, i) => Wait(read[(candidate, i)])
            );
        }
        if (Wants("change"))
        {
            var read = Together(SimulatedReport.ChangeCases, candidates, 20 * scale, ref pauses);
            SimulatedReport.Table(
                "Relay: wait p99 through a change, ms (compared with CUBIC, no limit set)",
                SimulatedReport.ChangeCases.Select(c => $"{c.Change} {c.Players}x{c.Load / 1000}K"),
                candidates,
                (candidate, i) => Wait(read[(candidate, i)])
            );
        }
        if (Wants("policed"))
        {
            var read = Together(SimulatedReport.PolicedCases, candidates, 12 * scale, ref pauses);
            double Lost(Candidate candidate, int i) =>
                100.0
                * read[(candidate, i)].Sum(r => r.Dropped)
                / read[(candidate, i)].Sum(r => r.Offered);
            SimulatedReport.Table(
                "Relay: policed loss, % (pass: at most twice CUBIC's)",
                SimulatedReport.PolicedCases.Select(c =>
                    $"{c.Rate / 1000}K {c.RoundTrip / Ms}ms {c.Players}x{c.Load / 1000}K"
                ),
                candidates,
                (candidate, i) =>
                    $"{Lost(candidate, i):0.0} x{Lost(candidate, i) / Lost(Candidate.Plain, i):0.00}"
            );
        }
        if (Wants("shared"))
        {
            var read = Together(SimulatedReport.SharedCases, candidates, 6 * scale, ref pauses);
            SimulatedReport.Table(
                "Relay: throughput beside our own CUBIC in packets as large, as a multiple of its (pass: at most 1.5)",
                SimulatedReport.SharedCases.Select(c =>
                    $"{c.Rate / 1000}K {c.RoundTrip / Ms}ms {c.Buffer:0.#}"
                ),
                candidates,
                (candidate, i) =>
                    $"{read[(candidate, i)].Sum(r => r.Ours) / (double)Math.Max(1, read[(candidate, i)].Sum(r => r.Tcp)):0.00}"
            );
        }
        Console.WriteLine(
            $"longest pause of any relay, server or client thread: {pauses / (double)Ms:0.0} ms"
        );
    }

    static string Wait(List<long>[] runs) =>
        $"{Measure.Percentile([.. runs.SelectMany(r => r)], 0.99) / Ms:0}";

    static Dictionary<(Candidate, int), T[]> Together<T>(
        IReadOnlyList<ICase<T>> cases,
        Candidate[] candidates,
        int seeds,
        ref long pauses
    )
    {
        List<((Candidate, int) Key, RelayedNetwork Network, long Until, Func<T>[] Reads)> running =
        [];
        foreach (var candidate in candidates)
        {
            for (var i = 0; i < cases.Count; i++)
            {
                var network = new RelayedNetwork();
                var reads = new Func<T>[seeds];
                for (var seed = 0; seed < seeds; seed++)
                    reads[seed] = cases[i].Place(network, candidate, (ulong)(seed + 1));
                running.Add(((candidate, i), network, cases[i].Until, reads));
            }
        }
        var threads = running.Select(r => new Thread(() => r.Network.Run(r.Until))).ToArray();
        foreach (var thread in threads)
            thread.Start();
        foreach (var thread in threads)
            thread.Join();
        foreach (var run in running)
        {
            pauses = Math.Max(pauses, run.Network.WorstPause);
            run.Network.Dispose();
        }
        return running.ToDictionary(r => r.Key, r => r.Reads.Select(read => read()).ToArray());
    }
}
