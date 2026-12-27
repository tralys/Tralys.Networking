using System.Diagnostics.CodeAnalysis;
using Tralys.Networking.Boundary;
using Tralys.Networking.Dialling;
using Tralys.Networking.Endpoints;

namespace Tralys.Networking;

/// <summary>Connects to servers. One thread uses it, or one, the loop, receives and appends while another pumps. Nothing moves unless it is pumped.</summary>
public sealed class NetClient : IDisposable
{
    readonly LoopThread thread = new();
    readonly LoopSide<Hardware> loop;
    readonly ClientWorker worker;
    long numbered;

    /// <summary>Makes a client that is not connected yet.</summary>
    /// <param name="options">How to set it up.</param>
    /// <exception cref="ArgumentException">A setting cannot work.</exception>
    public NetClient(NetClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        loop = new LoopSide<Hardware>(
            1,
            options.ReceivedMessages,
            options.ReceivedBytes,
            new BlockPool<Hardware>()
        );
        worker = new ClientWorker(options, loop.Lanes[0]);
    }

    /// <summary>Whether every connection is over, and each server knows of it or can no longer be told. Until then <see cref="Pump"/> goes on telling it, and one that is let go of before may be kept by its server for <see cref="NetServerOptions.SilenceLimit"/>. Any thread.</summary>
    public bool IsDrained => worker.IsQuiet;

    /// <summary>Whether <see cref="Dispose"/> was called, after which there is nothing left to pump and a thread that does may end. Any thread.</summary>
    public bool IsDisposed => worker.IsDisposed;

    /// <summary>Begins to log in, and returns at once. The connection is ready when <see cref="ReceivedKind.Up"/> is received, or over when <see cref="ReceivedKind.Down"/> is, within <see cref="NetTiming.Login"/>.</summary>
    /// <param name="server">Where to.</param>
    /// <param name="hello">The application's bytes for the server, at most 3,900. Nothing secret: put a login ticket into the first message.</param>
    /// <returns>The connection. What is appended before it is up is sent once it is.</returns>
    /// <exception cref="ArgumentException">The server has no host or no valid port, or the hello is too long.</exception>
    /// <exception cref="ObjectDisposedException">The client is disposed.</exception>
    /// <exception cref="InvalidOperationException">The loop is another thread's.</exception>
    public Connection Connect(NetEndpoint server, ReadOnlySpan<byte> hello)
    {
        thread.Check();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(hello.Length, Prologue.LargestApplication);
        var options = worker.Options;
        var limits = options.Limits;
        var link = new Link<Hardware>((int)numbered, loop.Lanes[0], limits.Queue);
        var connection = new Connection(
            new ConnectionId(++numbered),
            link,
            loop,
            thread,
            limits.Queue,
            admission: null
        );
        link.Admit(limits.Queue);
        var said = new Hello(
            Prologue.Version,
            (uint)limits.Window,
            options.BuildId,
            [.. options.Fingerprints],
            hello.ToArray()
        );
        ObjectDisposedException.ThrowIf(!worker.TryDial(connection, said, server), this);
        loop.Open(link);
        return connection;
    }

    /// <summary>Tells the client that the device is certainly on another network now, so that every connection looks for a way from there at once rather than after a silence. Any thread.</summary>
    public void OnNetworkChanged() => worker.OnNetworkChanged(NetworkReport.OtherNetwork);

    /// <summary>Tells the client that some address of the device, or a route, has come or gone, which may have nothing to do with its connections. Each asks whether what it sends still leaves from the same address, and unless it is silent goes on undisturbed when it does. Any thread.</summary>
    public void OnAddressesChanged() => worker.OnNetworkChanged(NetworkReport.SomeAddress);

    /// <summary>Serves the connections. Never waits. An application that may stall for seconds, as a game that loads, needs a thread of its own for this, with <see cref="Park"/> in between: a client that is not pumped answers nobody, and its server lets go of it after <see cref="NetServerOptions.SilenceLimit"/>. Any other may call it every frame.</summary>
    /// <returns>True when anything moved, so that it should be called again at once.</returns>
    /// <exception cref="InvalidOperationException">Another thread is pumping or parking this client.</exception>
    public bool Pump() => worker.Pump();

    /// <summary>Blocks the pumping thread until <see cref="Pump"/> may have something to do. Not for the thread that draws frames. Once <see cref="IsDisposed"/> it never will, and this returns within 50 ms.</summary>
    /// <param name="atMost">How long, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <exception cref="InvalidOperationException">Another thread is pumping or parking this client.</exception>
    public void Park(TimeSpan atMost) => worker.Park(atMost);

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
        if (!loop.TryReceive(out var arrival))
        {
            received = default;
            return false;
        }
        received = Arrivals.Read(arrival, worker.Clock);
        return true;
    }

    /// <summary>Sends what was appended, on every connection. Never waits.</summary>
    /// <exception cref="InvalidOperationException">The loop is another thread's.</exception>
    public void Flush()
    {
        thread.Check();
        loop.Flush();
    }

    /// <summary>Cuts every connection off. Each is still received as <see cref="ReceivedKind.Down"/>. To say goodbye first, close them and pump until <see cref="IsDrained"/>. Any thread.</summary>
    public void Dispose() => worker.Dispose();
}
