using System.Runtime.CompilerServices;

namespace Tralys.Networking.Testing;

/// <summary>A bad network for real clients: what they send and receive on their own sockets, by the real clock, is held back or lost on its way as <see cref="Path"/> says. The server needs nothing. For development and load tests. One serves any number of clients and starts no thread.</summary>
/// <remarks>
/// <para>UDP packets move on when their client is pumped, so one that is pumped once a frame gets them up to a frame late.</para>
/// <para>Over TLS nothing is lost, and <see cref="SimPath.LossPercent"/> costs no time there either. What is sent while the path is down arrives once it is up. A login takes three round trips before its first byte. <see cref="SimPath.QueueBytes"/> holds back what the client writes, but not what its server does.</para>
/// </remarks>
public sealed class BadNetwork
{
    readonly ConditionalWeakTable<BadLine, object?> lines = [];
    volatile SimPath path;

    /// <summary>Makes a network that no client is on yet.</summary>
    /// <param name="path">What it is like.</param>
    public BadNetwork(SimPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        this.path = path;
    }

    /// <summary>What the network is like now, for every client on it. Any thread may set it at any time. What waits for its turn goes on at the new rate, and what is past that keeps the delay it was given.</summary>
    public SimPath Path
    {
        get => path;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            path = value;
            foreach (var (line, _) in lines)
                line.OnPathChanged();
        }
    }

    /// <summary>Puts a client on this network, in front of the one its options have. Do this last: whatever else sets a client's network, as for a WebSocket, takes this one's place.</summary>
    /// <param name="options">Its options.</param>
    /// <returns>The same, on a line of its own with the whole of <see cref="SimPath.BytesPerSecond"/> each way. Clients made from one result share that line, so call this for each that should have its own.</returns>
    public NetClientOptions Attach(NetClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var line = new BadLine(this, options);
        lines.Add(line, null);
        return options with { Network = line };
    }
}
