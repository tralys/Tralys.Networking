using Tralys.Networking.Spikes.Engine;
using Tralys.Networking.Spikes.SpeedControl;
using Tralys.Networking.Spikes.Workers;

var options = new Queue<string>(args);
var spike = options.Count > 0 ? options.Dequeue() : "";
int Number(string name, int fallback)
{
    var at = Array.IndexOf(args, name);
    return at >= 0 ? int.Parse(args[at + 1]) : fallback;
}

var parts = Array.IndexOf(args, "--only") is >= 0 and var at ? args[at + 1].Split(',') : [];

switch (spike)
{
    case "speed-sim":
        new SimulatedReport(
            Number("--threads", 8),
            Number("--scale", 1),
            Number("--first-seed", 1)
        ).Run(args.Contains("--sweep") ? Candidate.Sweep : Candidate.All, parts);
        return 0;
    case "speed":
        new SimulatedReport(Number("--threads", 8), 1, 1).Run(Candidate.All, parts);
        new RelayedReport(1).Run(parts);
        return 0;
    case "speed-relay":
        new RelayedReport(Number("--scale", 1)).Run(parts);
        return 0;
    case "workers":
        WorkerReport.Run(
            new Crowd(
                Number("--connections", 2_000),
                Number("--rate", 50_000),
                Number("--round-trip", 50) * Clock.Millisecond,
                0.01
            ),
            Number("--seconds", 8),
            Number("--workers", 0) is > 0 and var workers ? [workers] : [1, 2, 3, 4],
            args.Contains("--offload") ? [true]
                : args.Contains("--plain") ? [false]
                : [false, true]
        );
        return 0;
    default:
        Console.Error.WriteLine(
            "usage: workers [--workers n] [--offload|--plain] [--seconds n] [--connections n] [--rate n]"
        );
        Console.Error.WriteLine(
            "       speed [--only burst,change,policed,shared]: both of the next two"
        );
        Console.Error.WriteLine(
            "       speed-relay [--scale n] [--only burst,change,policed,shared]"
        );
        Console.Error.WriteLine(
            "       speed-sim [--threads n] [--scale n] [--first-seed n] [--sweep] [--only burst,policed,far,lossy,shared,change,fade,reorder,harder]"
        );
        return 2;
}
