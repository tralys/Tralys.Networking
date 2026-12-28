using Tralys.Networking.Spikes.Engine;

namespace Tralys.Networking.Spikes.SpeedControl;

sealed class SimulatedReport(int threads, int scale, int firstSeed)
{
    const long Ms = Clock.Millisecond;
    const int FadeSeeds = 240;
    const int Limit = 250;

    public static readonly BurstCase[] BurstCases =
    [
        new(50 * Ms, 0.01, 0),
        new(50 * Ms, 0.01, 30 * Ms),
        new(100 * Ms, 0.01, 0),
        new(100 * Ms, 0.01, 30 * Ms),
    ];

    public static readonly PolicedCase[] PolicedCases =
    [
        new(250_000, 16_000, 100 * Ms, 3, 80_000),
        new(250_000, 16_000, 50 * Ms, 3, 80_000),
        new(250_000, 16_000, 100 * Ms, 3, 72_000),
        new(125_000, 16_000, 100 * Ms, 1, 114_000),
        new(125_000, 16_000, 100 * Ms, 1, 154_000),
    ];

    public static readonly SharedCase[] SharedCases =
    [
        .. from rate in new[] { 250_000L, 625_000L }
        from roundTrip in new[] { 40 * Ms, 100 * Ms }
        from buffer in new[] { 0.5, 1, 4 }
        select new SharedCase(rate, roundTrip, buffer),
    ];

    static readonly SharedCase[] varyingShares =
    [
        .. SharedCases.Select(c => c with { Jitter = 30 * Ms }),
    ];

    public static readonly ChangeCase[] ChangeCases =
    [
        new(Change.Address, 28_000),
        new(Change.Address, 154_000),
        new(Change.None, 80_000, 4),
    ];

    static readonly NarrowedCase[] narrowed =
    [
        .. from rate in new[] { 32_000L, 64_000L, 125_000L }
        from roundTrip in new[] { 40 * Ms, 100 * Ms }
        from buffer in new[] { 0.5, 1, 4 }
        select new NarrowedCase(rate, roundTrip, buffer),
    ];

    static readonly LossyCase[] lossy =
    [
        .. from roundTrip in new[] { 100 * Ms, 200 * Ms }
        from loss in new[] { 0.03, 0.05, 0.1 }
        from load in new[] { 28_000L, 64_000L, 150_000L }
        select new LossyCase(roundTrip, loss, load),
    ];

    static readonly FadeCase[] fades =
    [
        .. from roundTrip in new[] { 50 * Ms, 100 * Ms }
        from fade in new[] { 20 * Ms, 50 * Ms, 100 * Ms }
        select new FadeCase(roundTrip, fade, 0.01),
    ];

    static readonly ReorderCase[] reorders =
    [
        new(100 * Ms, 0, 0.03, false),
        new(50 * Ms, 30 * Ms, 0.03, false),
        new(100 * Ms, 30 * Ms, 0.01, false),
        new(100 * Ms, 30 * Ms, 0.03, false),
        new(100 * Ms, 1 * Ms, 0, true),
        new(100 * Ms, 30 * Ms, 0, true),
    ];

    static readonly PolicedCase[] farPoliced =
    [
        new(125_000, 16_000, 150 * Ms, 1, 154_000),
        new(125_000, 16_000, 200 * Ms, 1, 154_000),
        new(125_000, 16_000, 300 * Ms, 1, 154_000),
        new(250_000, 16_000, 200 * Ms, 3, 80_000),
    ];

    static readonly BurstCase[] harderBursts =
    [
        new(100 * Ms, 0.01, 30 * Ms, 10),
        new(100 * Ms, 0.01, 0, 10),
        new(50 * Ms, 0.02, 30 * Ms),
        new(100 * Ms, 0.02, 30 * Ms),
        new(100 * Ms, 0.01, 50 * Ms),
        new(20 * Ms, 0.01, 30 * Ms),
    ];

    static readonly SharedCase[] harderShares =
    [
        new(250_000, 40 * Ms, 0.5, Load: 154_000),
        new(250_000, 40 * Ms, 4, Load: 154_000),
        new(250_000, 100 * Ms, 1, Load: 154_000),
        new(250_000, 100 * Ms, 4, Load: 154_000),
    ];

    public void Run(IReadOnlyList<Candidate> candidates, IReadOnlyCollection<string> only)
    {
        bool Wants(string part) => only.Count == 0 || only.Contains(part);
        if (Wants("burst"))
            Bursts("Burst p99, ms (pass: under 250)", BurstCases, candidates, 200);
        if (Wants("policed"))
            Policed(PolicedCases, candidates);
        if (Wants("far"))
            Policed(farPoliced, candidates);
        if (Wants("lossy"))
            Table(
                "Wait p99 on a link that loses packets at any speed, ms (no limit set)",
                lossy.Select(c => $"{c.RoundTrip / Ms}ms {c.Loss * 100:0}% {c.Load / 1000}K"),
                candidates,
                (candidate, i) => $"{Burst(lossy[i], candidate, 12 * scale):0}"
            );
        if (Wants("reorder"))
            Table(
                "Burst p99 with packets out of order, 1% lost, ms (pass: under 250)",
                reorders.Select(c =>
                    c.Unordered
                        ? $"{c.RoundTrip / Ms}ms any {c.Jitter / Ms}"
                        : $"{c.RoundTrip / Ms}ms 0-{c.Jitter / Ms} {c.Late * 100:0}% late"
                ),
                candidates,
                (candidate, i) => $"{Burst(reorders[i], candidate, 200 * scale):0}"
            );
        if (Wants("shared"))
        {
            Shares(
                "Throughput beside our own CUBIC in packets as large, as a multiple of its (pass: at most 1.5)",
                SharedCases,
                candidates
            );
            Shares(
                "The same with 0-30 ms of varying delay (pass: at most 1.5)",
                varyingShares,
                candidates
            );
        }
        if (Wants("change"))
        {
            Table(
                "Wait p99 through a change, ms (compared with CUBIC, no limit set)",
                ChangeCases.Select(c => $"{c.Change} {c.Players}x{c.Load / 1000}K"),
                candidates,
                (candidate, i) => $"{Burst(ChangeCases[i], candidate, 40 * scale):0}"
            );
            Table(
                $"1 MB/s falls below a load of {NarrowedCase.Load / 1000}K: dropped in the 10 s after, % and compared with CUBIC, and the wait in the queue, ms",
                narrowed.Select(c => $"{c.Rate / 1000}K {c.RoundTrip / Ms}ms {c.Buffer:0.#}"),
                candidates,
                (candidate, i) =>
                {
                    var (dropped, wait) = Narrowed(narrowed[i], candidate);
                    var plain = Narrowed(narrowed[i], Candidate.Plain).Dropped;
                    return $"{dropped:0.0} x{dropped / plain:0.00} {wait:0}";
                }
            );
        }
        if (Wants("fade"))
            Table(
                $"10 s at 154K while 80% is lost for a moment every 2 s or so, p99 ms and what took over {Limit} (pass: under {Limit})",
                fades.Select(c => $"{c.RoundTrip / Ms}ms fade {c.Fade / Ms}"),
                candidates,
                (candidate, i) => Fade(fades[i], candidate)
            );
        if (!Wants("harder"))
            return;
        Bursts("Not in the pass list: harder bursts, p99 ms", harderBursts, candidates, 100);
        Shares("Not in the pass list: share at a load", harderShares, candidates);
    }

    void Bursts(string title, BurstCase[] cases, IReadOnlyList<Candidate> candidates, int seeds) =>
        Table(
            title,
            cases.Select(c =>
                $"{c.RoundTrip / Ms}ms 0-{c.Jitter / Ms} {c.Loss * 100:0}% {c.Seconds}s"
            ),
            candidates,
            (candidate, i) => $"{Burst(cases[i], candidate, seeds * scale):0}"
        );

    void Policed(PolicedCase[] cases, IReadOnlyList<Candidate> candidates)
    {
        var plain = cases.Select(c => Policed(c, Candidate.Plain, 24 * scale).Loss).ToArray();
        Table(
            "Policed loss, % (pass: at most twice CUBIC's)",
            cases.Select(c =>
                $"{c.Rate / 1000}K {c.RoundTrip / Ms}ms {c.Players}x{c.Load / 1000}K"
            ),
            candidates,
            (candidate, i) =>
            {
                var (loss, rate) = Policed(cases[i], candidate, 24 * scale);
                return $"{loss:0.0} x{loss / plain[i]:0.00} {rate:0}K";
            }
        );
    }

    void Shares(string title, SharedCase[] cases, IReadOnlyList<Candidate> candidates) =>
        Table(
            title,
            cases.Select(c =>
                $"{c.Rate / 1000}K {c.RoundTrip / Ms}ms {c.Buffer:0.#}{(c.Load > 0 ? "L" : "")}{(c.Jitter > 0 ? "J" : "")}"
            ),
            candidates,
            (candidate, i) => $"{Share(cases[i], candidate, 12 * scale):0.00}"
        );

    public static void Table(
        string title,
        IEnumerable<string> columns,
        IReadOnlyList<Candidate> candidates,
        Func<Candidate, int, string> cell
    )
    {
        var names = columns.ToArray();
        var text = new System.Text.StringBuilder($"{title}\n{"", -14}");
        foreach (var name in names)
            text.Append($"{name, 19}");
        foreach (var candidate in candidates)
        {
            text.Append($"\n{candidate.Name, -14}");
            for (var i = 0; i < names.Length; i++)
                text.Append($"{cell(candidate, i), 19}");
        }
        Console.WriteLine(text.AppendLine());
    }

    double Burst(ICase<List<long>> c, Candidate candidate, int seeds)
    {
        var waits = Each(c, candidate, seeds).SelectMany(w => w).ToArray();
        return Measure.Percentile(waits, 0.99) / Ms;
    }

    string Fade(FadeCase c, Candidate candidate)
    {
        var waits = Each(c, candidate, FadeSeeds * scale).SelectMany(w => w).ToArray();
        var late = waits.Count(wait => wait > Limit * Ms) / (double)waits.Length;
        return $"{Measure.Percentile(waits, 0.99) / Ms:0} {late:0.0%}";
    }

    (double Loss, double Rate) Policed(PolicedCase c, Candidate candidate, int seeds)
    {
        var runs = Each(c, candidate, seeds);
        return (
            100.0 * runs.Sum(r => r.Dropped) / runs.Sum(r => r.Offered),
            runs.Average(r => r.Delivered) / 26 / c.Players / 1000
        );
    }

    (double Dropped, double Wait) Narrowed(NarrowedCase c, Candidate candidate)
    {
        var runs = Each(c, candidate, 24 * scale);
        var (dropped, offered) = (runs.Sum(r => r.Dropped), runs.Sum(r => r.Offered));
        return (
            100.0 * dropped / offered,
            runs.Sum(r => r.Waited) / (double)(offered - dropped) / Ms
        );
    }

    double Share(SharedCase c, Candidate candidate, int seeds)
    {
        var runs = Each(c, candidate, seeds);
        return runs.Sum(r => r.Ours) / (double)Math.Max(1, runs.Sum(r => r.Tcp));
    }

    T[] Each<T>(ICase<T> c, Candidate candidate, int seeds)
    {
        var results = new T[seeds];
        Parallel.For(
            0,
            seeds,
            new ParallelOptions { MaxDegreeOfParallelism = threads },
            i =>
            {
                var simulation = new Simulation();
                var read = c.Place(simulation, candidate, (ulong)(i + firstSeed));
                simulation.Run(c.Until);
                results[i] = read();
            }
        );
        return results;
    }
}
