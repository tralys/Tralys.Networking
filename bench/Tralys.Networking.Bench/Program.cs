using Tralys.Networking.Bench;

const double Limit = 0.70;
const double Tolerance = 0.05;

int Number(string name, int fallback)
{
    var at = Array.IndexOf(args, name);
    return at >= 0 ? int.Parse(args[at + 1]) : fallback;
}

if (args is ["flood", ..])
{
    var flood = new FloodOptions();
    new Flood(
        flood with
        {
            PerSecond = Number("--per-second", flood.PerSecond),
            Networks = Number("--networks", flood.Networks),
            LoginsPerSecond = Number("--logins", flood.LoginsPerSecond),
            Seconds = Number("--seconds", flood.Seconds),
            HelloAfterMs = Number("--hello-after", flood.HelloAfterMs),
        }
    ).Run();
    return 0;
}

var options = new CrowdOptions();
options = options with
{
    Connections = Number("--connections", options.Connections),
    Workers = Number("--workers", options.Workers),
    BytesPerSecond = Number("--rate", options.BytesPerSecond),
    FramesPerSecond = Number("--frames", options.FramesPerSecond),
    RoundTripMs = Number("--round-trip", options.RoundTripMs),
    Seconds = Number("--seconds", options.Seconds),
    ClientThreads = Number("--client-threads", options.ClientThreads),
    IsOnUdp = !args.Contains("--tls"),
    IsPlayerByPlayer = args.Contains("--player-by-player"),
};
if (args is ["players", var port, ..])
{
    new Players(options, int.Parse(port)).Run();
    return 0;
}

Console.WriteLine(
    $"{options.Connections} connections at {options.BytesPerSecond / 1_000} KB/s in {options.FramesPerSecond} messages, {(options.IsOnUdp ? $"UDP, {options.RoundTripMs} ms, {options.Loss:P0} lost each way" : "TLS, nothing delayed or lost")}, {options.Workers} workers, machine load {File.ReadAllText("/proc/loadavg").Split(' ')[0]} on {Environment.ProcessorCount} threads"
);
var reading = new Crowd(options, args).Run();
var packets = Math.Max(1, reading.Packets);
var worked = reading.Workers.Sum(worker => worker.Cpu);
var interrupted = reading.Cores.Sum(core => core.Interrupts);
var each = 1_000.0 * options.Seconds * options.Connections;
var (asked, appended, delivered) = (
    options.BytesPerSecond / 1_000.0,
    reading.Appended.Bytes / each,
    reading.Players.Bytes / each
);
string[] wrong =
[
    .. options.IsOnUdp && reading.OnUdp < options.Connections
        ? [$"only {reading.OnUdp} of {options.Connections} players are on UDP"]
        : Array.Empty<string>(),
    .. appended < asked * (1 - Tolerance)
        ? [$"the loop appended {appended:0.0} KB/s of {asked:0.0}"]
        : Array.Empty<string>(),
    .. Math.Abs(delivered - appended) > appended * Tolerance
        ? [$"players got {delivered:0.0} KB/s while {appended:0.0} was appended"]
        : Array.Empty<string>(),
    .. reading.Players.Missing > 0
        ? [$"{reading.Players.Missing:N0} messages came later than 5 s, or never"]
        : Array.Empty<string>(),
];
foreach (var why in wrong)
    Console.WriteLine($"NOT VALID       {why}");
Console.WriteLine(
    $"logged in       all within {reading.LoginSeconds:0.0} s, {reading.OnUdp} of {options.Connections} on UDP"
);
for (var i = 0; i < reading.Workers.Length; i++)
{
    var (worker, core) = (reading.Workers[i], reading.Cores[i]);
    var own = worker.Cpu + core.Interrupts;
    var verdict =
        wrong.Length > 0 ? "no verdict"
        : core.Busy < Limit ? $"under the limit of {Limit:P0}"
        : own < Limit ? $"over the limit of {Limit:P0} only with the others"
        : $"over the limit of {Limit:P0}";
    Console.WriteLine(
        $"worker {i}        its core {core.Busy:P0} busy: {worker.Cpu:P0} its thread, {core.Interrupts:P0} interrupts, {Math.Max(0, core.Busy - own):P0} other programs; {verdict}"
    );
}
Console.WriteLine(
    $"the process     {reading.Process:P0} of a core without interrupts: {worked:P0} the workers, {reading.Loop.Cpu:P0} the loop, {Math.Max(0, reading.Process - worked - reading.Loop.Cpu):P0} the thread pool and the rest"
);
Console.WriteLine(
    $"allocated       {reading.Workers.Sum(worker => worker.Allocated):N0} B by the workers, {reading.Loop.Allocated:N0} B by the loop, in {reading.Seconds:0} s"
);
Console.WriteLine(
    $"the loop        {reading.Append:P1} of a core appending, {reading.AppendNanoseconds:0} ns a message"
);
Console.WriteLine(
    $"delivered       {delivered:0.0} of {appended:0.0} KB/s in {reading.Players.Messages / (each / 1_000):0} messages each, half {Within(reading.Players.MedianMs)} and 99% {Within(reading.Players.SlowestMs)}"
);
if (options.IsOnUdp)
    Console.WriteLine(
        $"packets         {reading.Packets / reading.Seconds:N0} a second, {(worked + interrupted) * reading.Seconds * 1e6 / packets:0.0} us each with its acks and interrupts, {reading.Lost / (double)packets:P2} judged lost, {reading.Drops:N0} dropped by the system"
    );
return wrong.Length > 0 ? 1 : 0;

static string Within(int milliseconds) =>
    milliseconds > Players.LargestDelayMs
        ? $"later than {Players.LargestDelayMs} ms"
        : $"within {milliseconds} ms";
