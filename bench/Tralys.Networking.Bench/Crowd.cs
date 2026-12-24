using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Tralys.Networking.Spikes.Workers;

namespace Tralys.Networking.Bench;

sealed record CrowdOptions
{
    public int Connections { get; init; } = 2_000;
    public int Workers { get; init; } = 2;
    public int BytesPerSecond { get; init; } = 50_000;

    // What each connection is appended a second, and what each player sends.
    public int FramesPerSecond { get; init; } = 550;
    public int SentPerSecond { get; init; } = 10;
    public int TicksPerSecond { get; init; } = 19;
    public int RoundTripMs { get; init; } = 50;
    public double Loss { get; init; } = 0.01;
    public bool IsOnUdp { get; init; } = true;

    // One player's messages after another's, or each message to everyone before the next.
    public bool IsPlayerByPlayer { get; init; }
    public int Seconds { get; init; } = 8;
    public int ClientThreads { get; init; } = 10;
}

// What a thread did during the measured seconds.
readonly record struct Spent(double Cpu, long Allocated);

readonly record struct CoreSpent(double Busy, double Interrupts);

readonly record struct Appends(long Messages, long Bytes, long Took = 0)
{
    public static Appends operator +(Appends one, Appends other) =>
        new(one.Messages + other.Messages, one.Bytes + other.Bytes, one.Took + other.Took);
}

sealed record CrowdReading
{
    public Spent[] Workers { get; init; } = [];
    public CoreSpent[] Cores { get; init; } = [];
    public Spent Loop { get; init; }
    public double Process { get; init; }
    public double Append { get; init; }
    public double AppendNanoseconds { get; init; }
    public long Packets { get; init; }
    public long Lost { get; init; }
    public long Drops { get; init; }
    public int OnUdp { get; init; }
    public Appends Appended { get; init; }
    public PlayersReading Players { get; init; } = new(0, 0, 0, 0, 0);
    public double LoginSeconds { get; init; }
    public double Seconds { get; init; }
}

// A whole server with real clients on this machine. The loop gives everyone what a crowded fight would, once a tick.
sealed class Crowd(CrowdOptions options, string[] args)
{
    const int FirstWorkerCpu = 1;
    const long Warm = 3_000_000;

    readonly CrowdOptions options = options;
    readonly List<Exception> faults = [];
    int phase;
    volatile bool isStopping;

    public CrowdReading Run()
    {
        Native.KeepProcessOff(FirstWorkerCpu, options.Workers);
        using var server = new NetServer(
            new NetServerOptions
            {
                Listen = new IPEndPoint(IPAddress.IPv6Any, 0),
                Workers = options.Workers,
                UdpPorts = options.IsOnUdp ? new ushort[options.Workers] : [],
                MaxConnections = options.Connections,
                NotLoggedIn = new GateLimits(
                    options.Connections,
                    options.Connections,
                    options.Connections
                ),
                Handshaking = new GateLimits(
                    options.Connections,
                    options.Connections,
                    options.Connections
                ),
                Faulted = Keep,
            }
        );
        var workers = new Meter[options.Workers];
        var threads = new List<Thread>();
        for (var i = 0; i < options.Workers; i++)
        {
            var number = i;
            workers[i] = new Meter();
            threads.Add(new Thread(() => Guard(() => Work(server, number, workers[number]))));
        }
        foreach (var thread in threads)
            thread.Start();
        using var players = Players.Start(server.LocalEndPoint.Port, args);
        var reading = default(CrowdReading);
        Guard(() => reading = Loop(server, workers, players));
        players.Kill();
        isStopping = true;
        foreach (var thread in threads)
            thread.Join();
        return reading is not null && faults.Count == 0
            ? reading
            : throw new AggregateException(faults);
    }

    void Keep(Exception fault)
    {
        lock (faults)
            faults.Add(fault);
        isStopping = true;
    }

    void Guard(Action run)
    {
        try
        {
            run();
        }
        catch (Exception fault)
        {
            Keep(fault);
        }
    }

    void Work(NetServer server, int number, Meter meter)
    {
        Native.PinTo(FirstWorkerCpu + number);
        while (!isStopping)
        {
            meter.See(Volatile.Read(ref phase));
            if (!server.PumpWorker(number))
                server.ParkWorker(number, TimeSpan.FromMilliseconds(50));
        }
    }

    CrowdReading Loop(NetServer server, Meter[] workers, Process players)
    {
        var began = Clock.Now;
        var connections = LogIn(server, players);
        var loggedIn = Clock.Now;
        var from = loggedIn + Warm;
        var until = from + (options.Seconds * 1_000_000L);
        players.StandardInput.WriteLine($"{from} {until}");

        var frames = new byte[(options.BytesPerSecond / options.FramesPerSecond) + 1];
        var sizes = new int[(options.FramesPerSecond / options.TicksPerSecond) + 1];
        var every = 1_000_000L / options.TicksPerSecond;
        var (next, ticks, written) = (loggedIn, 0L, 0L);
        var (work, measured) = (default(Appends), default(Appends));
        var meter = new Meter();
        while (Clock.Now < from)
            Tick();

        work = default;
        var startedAt = Clock.Now;
        Volatile.Write(ref phase, 1);
        var before = Read(connections);
        meter.See(1);
        while (Clock.Now < until)
            Tick();

        var seconds = (Clock.Now - startedAt) / 1e6;
        Volatile.Write(ref phase, 2);
        meter.See(2);
        var reading = Compare(before, Read(connections), work, seconds);
        players.StandardInput.WriteLine(measured.Messages);
        var heard = players.StandardOutput.ReadLineAsync();
        while (!heard.IsCompleted || !workers.All(worker => worker.HasRead))
            Tick();

        return reading with
        {
            Appended = measured,
            LoginSeconds = (loggedIn - began) / 1e6,
            Workers = [.. workers.Select(worker => worker.Spent)],
            Loop = meter.Spent,
            Players =
                JsonSerializer.Deserialize<PlayersReading>(heard.Result ?? "null")
                ?? throw new InvalidOperationException("the players said nothing"),
        };

        void Tick()
        {
            Hear(server, players, connections);
            var perTick = Part(ticks++, options.FramesPerSecond, options.TicksPerSecond);
            var bytes = 0L;
            for (var i = 0; i < perTick; i++)
                bytes += sizes[i] = Part(
                    written++,
                    options.BytesPerSecond,
                    options.FramesPerSecond
                );
            var said = new Appends((long)perTick * connections.Count, bytes * connections.Count);
            // Its own time, or a busy machine's other work would count.
            var (started, startedCpu) = (Clock.Now, Native.ThreadTime());
            BinaryPrimitives.WriteInt64LittleEndian(frames, started);
            var (rounds, each) = options.IsPlayerByPlayer ? (1, perTick) : (perTick, 1);
            for (var round = 0; round < rounds; round++)
                foreach (var connection in connections)
                    for (var i = 0; i < each; i++)
                        if (!connection.Append(frames.AsSpan(0, sizes[round + i])))
                            throw new InvalidOperationException("a player's queue is closed");
            server.Flush();
            work += said with { Took = Native.ThreadTime() - startedCpu };
            if (started >= from && started < until)
                measured += said;
            next += every;
            var wait = next - Clock.Now;
            if (wait > 0)
                Thread.Sleep(TimeSpan.FromMicroseconds(wait));
            else
                next = Clock.Now;
        }
    }

    List<Connection> LogIn(NetServer server, Process players)
    {
        var connections = new List<Connection>(options.Connections);
        var giveUpAt = Clock.Now + 120_000_000;
        while (true)
        {
            Hear(server, players, connections);
            if (connections.Count == options.Connections)
                return connections;
            if (Clock.Now > giveUpAt)
                throw new TimeoutException($"only {connections.Count} logged in: {server.Stats}");
            server.Park(TimeSpan.FromMilliseconds(5));
        }
    }

    void Hear(NetServer server, Process players, List<Connection> connections)
    {
        if (isStopping)
            throw new OperationCanceledException("a thread failed");
        if (players.HasExited)
            throw new InvalidOperationException("the players' process has ended");
        while (server.TryReceive(out var received))
            switch (received.Kind)
            {
                case ReceivedKind.Up:
                    received.Connection.Admit();
                    connections.Add(received.Connection);
                    break;
                case ReceivedKind.Down:
                    throw new InvalidOperationException(
                        $"lost a player: {received.Cause} {received.Reason:x}, {received.Text}"
                    );
            }
    }

    static CrowdReading Compare(Totals before, Totals after, Appends work, double seconds) =>
        new()
        {
            Cores =
            [
                .. after.Cores.Zip(
                    before.Cores,
                    (end, start) =>
                    {
                        var total = (double)Math.Max(1, end.Total - start.Total);
                        return new CoreSpent(
                            (end.Busy - start.Busy) / total,
                            (end.Interrupts - start.Interrupts) / total
                        );
                    }
                ),
            ],
            Process = (after.Cpu - before.Cpu) / seconds,
            Append = work.Took / 1e6 / seconds,
            AppendNanoseconds = work.Took * 1_000.0 / work.Messages,
            Packets = after.Sent - before.Sent,
            Lost = after.Lost - before.Lost,
            Drops = after.Drops - before.Drops,
            OnUdp = after.OnUdp,
            Seconds = seconds,
        };

    static int Part(long number, int total, int parts) =>
        (int)(((number + 1) * total / parts) - (number * total / parts));

    Totals Read(List<Connection> connections)
    {
        var (sent, lost, onUdp) = (0L, 0L, 0);
        foreach (var connection in connections)
        {
            var stats = connection.Stats;
            sent += stats.PacketsSent;
            lost += stats.PacketsLost;
            onUdp += stats.IsOnUdp ? 1 : 0;
        }
        return new Totals(
            Environment.CpuUsage.TotalTime.TotalSeconds,
            [.. Enumerable.Range(FirstWorkerCpu, options.Workers).Select(Native.CpuTicks)],
            sent,
            lost,
            onUdp,
            Drops()
        );
    }

    // Everything the system dropped on any UDP socket, which on a busy machine may be somebody else's.
    static long Drops() =>
        File.ReadLines("/proc/net/udp6")
            .Skip(1)
            .Sum(line => long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1]));

    readonly record struct Totals(
        double Cpu,
        (long Busy, long Interrupts, long Total)[] Cores,
        long Sent,
        long Lost,
        int OnUdp,
        long Drops
    );

    // Reads the thread that calls it, at the start and the end of the measured time.
    sealed class Meter
    {
        long wall;
        long cpu;
        long allocated;
        volatile int seen;

        public bool HasRead => seen == 2;
        public Spent Spent { get; private set; }

        public void See(int phase)
        {
            if (phase == seen)
                return;
            var (atWall, atCpu, atAllocated) = (
                Clock.Now,
                Native.ThreadTime(),
                GC.GetAllocatedBytesForCurrentThread()
            );
            if (phase == 2)
                Spent = new Spent((atCpu - cpu) / (double)(atWall - wall), atAllocated - allocated);
            (wall, cpu, allocated) = (atWall, atCpu, atAllocated);
            seen = phase;
        }
    }
}
