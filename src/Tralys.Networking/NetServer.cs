using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using Tralys.Networking.Boundary;
using Tralys.Networking.Endpoints;
using Tralys.Networking.Udp;

namespace Tralys.Networking;

/// <summary>How a server is doing. Two numbers are of this moment, and the others count from its start.</summary>
public readonly record struct ServerStats
{
    /// <summary>Connections now, those still logging in included.</summary>
    public int Connections { get; init; }

    /// <summary>Who has not logged in now: some of the connections, and those still busy with TLS.</summary>
    public int NotLoggedIn { get; init; }

    /// <summary>Clients told why they may not come in.</summary>
    public long Refused { get; init; }

    /// <summary>Clients that found no place, lost it to a newcomer before they had logged in, or did not get through TLS.</summary>
    public long TurnedAway { get; init; }

    /// <summary>Connections that ended in silence, or whose login took too long.</summary>
    public long TimedOut { get; init; }

    /// <summary>UDP packets for no connection there is.</summary>
    public long UnknownIds { get; init; }

    /// <summary>UDP packets that were not what they claimed.</summary>
    public long Forged { get; init; }

    /// <summary>Connections closed because too much was waiting.</summary>
    public long Overflowed { get; init; }

    /// <summary>Connections ended by a fault of ours, or of <see cref="NetServerOptions.Judge"/>.</summary>
    public long Faults { get; init; }
}

/// <summary>Takes connections. One thread, the loop, receives and appends; others pump its workers. The application starts all of them, and nothing moves unless every worker is pumped.</summary>
public sealed class NetServer : IDisposable
{
    readonly NetServerOptions options;
    readonly LoopThread thread = new();
    readonly LoopSide<Hardware> loop;
    readonly ServerWorker[] workers;
    readonly IAcceptor acceptor;
    readonly AcceptGate gate;
    readonly Counters counters;
    long drainBeganAt;
    TimeSpan drainsFor;
    bool isDisposed;

    /// <summary>Opens the ports and starts to accept. A login waits until its worker is pumped.</summary>
    /// <param name="options">How to set it up.</param>
    /// <exception cref="ArgumentException">A setting cannot work.</exception>
    /// <exception cref="SocketException">A port cannot be opened, and the message names it.</exception>
    public NetServer(NetServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        this.options = options;
        loop = new LoopSide<Hardware>(
            options.Workers,
            options.ReceivedMessages,
            options.ReceivedBytes,
            new BlockPool<Hardware>(),
            (int)Math.Min(int.MaxValue, options.SendMemory / Block.Size),
            options.MaxConnections,
            options.AfterLogin.Queue
        );
        counters = new Counters(options.Log, options.Time);
        gate = new AcceptGate(
            options.Handshaking,
            options.NotLoggedIn,
            options.MaxConnections,
            counters,
            options.Time
        );
        Door = new Door(options, gate, counters, Seat);
        workers = new ServerWorker[options.Workers];
        try
        {
            for (var i = 0; i < workers.Length; i++)
                workers[i] = new ServerWorker(options, loop, thread, counters, i, OpenUdp(i));
            acceptor = Named($"TCP {options.Listen}", () => options.Network.Listen(options, Door));
        }
        catch
        {
            foreach (var worker in workers)
                worker?.Dispose();
            throw;
        }
    }

    internal Door Door { get; }

    /// <summary>Where clients log in.</summary>
    public IPEndPoint LocalEndPoint => acceptor.LocalEndPoint;

    /// <summary>Whether everyone has been told and is gone, after <see cref="BeginDrain"/>. Only the loop's thread may ask, and it has to go on receiving for this to come true.</summary>
    public bool IsDrained => loop.IsDrained;

    /// <summary>Whether anybody else may come in: true until <see cref="BeginDrain"/> or <see cref="Dispose"/>. Any thread.</summary>
    public bool IsAccepting => Door.IsOpen;

    /// <summary>Whether <see cref="Dispose"/> was called, after which a worker has nothing left to do and its thread may end. Any thread.</summary>
    public bool IsDisposed => Volatile.Read(ref isDisposed);

    /// <summary>How it is doing. Any thread.</summary>
    public ServerStats Stats
    {
        get
        {
            return new ServerStats
            {
                Connections = gate.Seated,
                NotLoggedIn = gate.Count,
                Refused = counters[Counted.Refused],
                TurnedAway = counters[Counted.TurnedAway],
                TimedOut = counters[Counted.TimedOut],
                UnknownIds = counters[Counted.UnknownIds],
                Forged = counters[Counted.Forged],
                Overflowed = counters[Counted.Overflowed],
                Faults = counters[Counted.Faults],
            };
        }
    }

    // What connections still hold. All of it is given back once they are gone.
    internal (int Sessions, int Ids, int Places, int SendBlocks, int ReceiveBlocks) Held =>
        (
            workers.Sum(worker => worker.SessionCount),
            workers.Sum(worker => worker.IdCount),
            gate.Held,
            loop.BlocksRented,
            workers.Sum(worker => worker.ReceivePool.Rented)
        );

    /// <summary>Serves one worker's connections. Never waits.</summary>
    /// <param name="worker">Which of the <see cref="NetServerOptions.Workers"/>, from 0. One thread each.</param>
    /// <returns>True when anything moved, so that it should be called again at once.</returns>
    /// <exception cref="InvalidOperationException">Another thread is pumping or parking this worker.</exception>
    public bool PumpWorker(int worker) => workers[worker].Pump();

    /// <summary>Blocks a worker's thread until <see cref="PumpWorker"/> may have something to do. Once <see cref="IsDisposed"/> it never will, and this returns within 50 ms.</summary>
    /// <param name="worker">Which of the workers.</param>
    /// <param name="atMost">How long, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <exception cref="InvalidOperationException">Another thread is pumping or parking this worker.</exception>
    public void ParkWorker(int worker, TimeSpan atMost) => workers[worker].Park(atMost);

    /// <summary>Makes the calling thread the loop's until the turn is disposed, for an application where one thread receives and another appends. It waits while another thread has its turn. One with a single loop thread never needs this.</summary>
    /// <exception cref="InvalidOperationException">This thread has its turn already, or one has the loop for good by using it without a turn.</exception>
    public LoopTurn TakeLoop() => new(thread);

    /// <summary>Takes the next thing received. Never waits. The bytes of the one before are gone with this call.</summary>
    /// <param name="received">What was received.</param>
    /// <returns>False when nothing is waiting.</returns>
    /// <exception cref="InvalidOperationException">The loop is another thread's.</exception>
    public bool TryReceive([MaybeNullWhen(false)] out Received received)
    {
        thread.Check();
        if (loop.IsDraining && options.Time.GetElapsedTime(drainBeganAt) >= drainsFor)
            loop.AbortAll();
        while (loop.TryReceive(out var arrival))
        {
            // A login that came to nothing is nobody's business.
            if (arrival.Kind == ReceivedKind.Down && arrival.Link is { IsUp: false })
                continue;
            received = Arrivals.Read(arrival, workers[arrival.Link?.Lane.Number ?? 0].Clock);
            return true;
        }
        received = default;
        return false;
    }

    /// <summary>Blocks until something may have been received. One thread at a time, whoever has the loop.</summary>
    /// <param name="atMost">How long, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    public void Park(TimeSpan atMost)
    {
        var milliseconds = Micros.ToMilliseconds(atMost);
        // Nobody else wakes the loop when the drain's time is up.
        if (loop is { IsDraining: true, IsCutOff: false })
        {
            // Less than nothing may read as InfiniteTimeSpan.
            var left = drainsFor - options.Time.GetElapsedTime(drainBeganAt);
            milliseconds =
                left > TimeSpan.Zero ? Math.Min(milliseconds, Micros.ToMilliseconds(left)) : 0;
        }
        loop.Bell.Park(milliseconds);
    }

    /// <summary>Sends what was appended, to everyone. Never waits.</summary>
    /// <exception cref="InvalidOperationException">The loop is another thread's.</exception>
    public void Flush()
    {
        thread.Check();
        loop.Flush();
    }

    /// <summary>Sends what was appended, to these only.</summary>
    /// <param name="connections">Those who should not wait for the next full flush.</param>
    /// <exception cref="ArgumentException">One of them is not this server's, and nothing was sent.</exception>
    /// <exception cref="InvalidOperationException">The loop is another thread's.</exception>
    public void Flush(ReadOnlySpan<Connection> connections)
    {
        thread.Check();
        foreach (var connection in connections)
            if (connection?.IsOf(loop) != true)
                throw new ArgumentException(
                    "holds a connection of another server or of a client",
                    nameof(connections)
                );
        var rings = 0UL;
        foreach (var connection in connections)
            rings |= loop.Flush(connection.Link);
        loop.Ring(rings);
    }

    /// <summary>Lets nobody else in, and closes everyone once what was appended has arrived. Returns at once: receive and pump until <see cref="IsDrained"/>. Only the loop's thread may call it: have a signal handler tell the loop.</summary>
    /// <param name="reason">A number for the clients, below <see cref="NetReason.First"/>.</param>
    /// <param name="atMost">After this long whoever is left is cut off, as anybody is who has not got everything within 10 seconds. <see cref="Timeout.InfiniteTimeSpan"/> leaves only the 10 seconds.</param>
    public void BeginDrain(uint reason, TimeSpan atMost)
    {
        thread.Check();
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(reason, NetReason.First);
        if (atMost == Timeout.InfiniteTimeSpan)
            atMost = TimeSpan.MaxValue;
        ArgumentOutOfRangeException.ThrowIfLessThan(atMost, TimeSpan.Zero);
        (drainBeganAt, drainsFor) = (options.Time.GetTimestamp(), atMost);
        LetNobodyIn();
        loop.BeginDrain(reason);
    }

    void LetNobodyIn()
    {
        Door.Shut();
        acceptor.Dispose();
    }

    void Seat(Accepted client) =>
        workers.MinBy(static worker => worker.SessionCount)?.Accept(client);

    IUdpPort? OpenUdp(int worker) =>
        options.UdpPorts.Count == 0
            ? null
            : Named(
                $"UDP {string.Join<IPEndPoint>(" and ", options.UdpEndPoints(worker))}",
                () => options.Network.OpenUdp(options, worker)
            );

    // The system says only that some address is taken, and there are several it could be.
    static T Named<T>(string what, Func<T> open)
    {
        try
        {
            return open();
        }
        catch (SocketException failed)
        {
            throw new SocketException(
                (int)failed.SocketErrorCode,
                $"{what} cannot be opened: {failed.Message}"
            );
        }
    }

    /// <summary>Cuts everyone off, each still to be received as <see cref="ReceivedKind.Down"/>, and closes the ports. A worker's UDP port stays open until no thread is inside <see cref="PumpWorker"/> or <see cref="ParkWorker"/> for it. Any thread.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref isDisposed, true))
            return;
        LetNobodyIn();
        foreach (var worker in workers)
            worker.Dispose();
    }
}
