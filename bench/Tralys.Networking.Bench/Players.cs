using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;

namespace Tralys.Networking.Bench;

// `Bytes` and `Messages` are what arrived in the measured time, the rest is about what was appended in it.
sealed record PlayersReading(long Bytes, long Messages, int MedianMs, int SlowestMs, long Missing);

sealed class Players(CrowdOptions options, int port)
{
    public const int LargestDelayMs = 5_000;

    readonly CrowdOptions options = options;
    readonly long[] delays = new long[LargestDelayMs + 1];
    long delivered;
    long messages;
    int up;
    long from = long.MaxValue;
    long until;

    public static Process Start(int port, string[] args) =>
        Process.Start(
            new ProcessStartInfo(
                Path.ChangeExtension(typeof(Players).Assembly.Location, null),
                ["players", $"{port}", .. args]
            )
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            }
        ) ?? throw new InvalidOperationException("the players did not start");

    public void Run()
    {
        for (var i = 0; i < options.ClientThreads; i++)
        {
            var number = i;
            new Thread(() => Guard(() => Play(number))) { IsBackground = true }.Start();
        }
        if (Console.ReadLine()?.Split(' ') is not [var first, var last])
            return;
        Volatile.Write(ref until, long.Parse(last));
        Volatile.Write(ref from, long.Parse(first));
        if (Console.ReadLine() is not { } appended)
            return;
        var missing = Await(long.Parse(appended));
        delays[LargestDelayMs] += missing;
        Console.WriteLine(
            JsonSerializer.Serialize(
                new PlayersReading(delivered, messages, Percentile(0.5), Percentile(0.99), missing)
            )
        );
        // Leaving now would cut the links while the server is still being read.
        _ = Console.ReadLine();
    }

    long Await(long appended)
    {
        var giveUpAt = Clock.Now + (LargestDelayMs * 1_000L);
        while (delays.Sum() < appended && Clock.Now < giveUpAt)
            Thread.Sleep(10);
        return Math.Max(0, appended - delays.Sum());
    }

    static void Guard(Action run)
    {
        try
        {
            run();
        }
        catch (Exception fault)
        {
            Console.Error.WriteLine(fault);
            Environment.Exit(1);
        }
    }

    void Play(int number)
    {
        var random = new Random(number);
        var said = new byte[40];
        using var endpoint = new NetClient(
            new NetClientOptions
            {
                Network = new FarNetwork(options.RoundTripMs * 1_000L, options.Loss, number),
                ReceivedMessages = 1 << 16,
                ReceivedBytes = 1 << 24,
            }
        );
        var count =
            (options.Connections / options.ClientThreads)
            + (number < options.Connections % options.ClientThreads ? 1 : 0);
        var own = new List<Connection>(count);
        for (var i = 0; i < count; i++)
            own.Add(endpoint.Connect(new NetEndpoint("localhost", port), []));
        var next = 0L;
        while (true)
        {
            var hasMoved = endpoint.Pump();
            while (endpoint.TryReceive(out var received))
                switch (received.Kind)
                {
                    case ReceivedKind.Up:
                        Interlocked.Increment(ref up);
                        break;
                    case ReceivedKind.Down:
                        throw new InvalidOperationException(
                            $"a player was cut off: {received.Cause} {received.Reason:x}, {received.Text}"
                        );
                    case ReceivedKind.Message:
                        Count(received.Bytes);
                        break;
                }
            if (Volatile.Read(ref up) == options.Connections && Clock.Now >= next)
            {
                foreach (var connection in own)
                    if (random.Next(options.TicksPerSecond) < options.SentPerSecond)
                        connection.Append(said);
                endpoint.Flush();
                next = Clock.Now + (1_000_000 / options.TicksPerSecond);
            }
            if (!hasMoved)
                endpoint.Park(TimeSpan.FromMilliseconds(5));
        }
    }

    void Count(ReadOnlySpan<byte> message)
    {
        var (now, appendedAt) = (Clock.Now, BinaryPrimitives.ReadInt64LittleEndian(message));
        if (IsMeasured(now))
        {
            Interlocked.Add(ref delivered, message.Length);
            Interlocked.Increment(ref messages);
        }
        if (IsMeasured(appendedAt))
            Interlocked.Increment(
                ref delays[Math.Clamp((now - appendedAt) / 1_000, 0, LargestDelayMs)]
            );
    }

    bool IsMeasured(long at) => at >= Volatile.Read(ref from) && at < Volatile.Read(ref until);

    int Percentile(double part)
    {
        var left = (long)(delays.Sum() * part);
        for (var i = 0; i < delays.Length; i++)
            if ((left -= delays[i]) < 0)
                return i + 1;
        return LargestDelayMs + 1;
    }
}
