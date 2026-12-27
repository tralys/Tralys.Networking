using System.Net;

namespace Tralys.Networking.Testing;

/// <summary>What a device's network does to what passes through it, each way.</summary>
public sealed record SimPath
{
    /// <summary>How long a packet takes one way, 25 ms unless set.</summary>
    public TimeSpan Delay
    {
        get;
        init => field = NotNegative(value);
    } = TimeSpan.FromMilliseconds(25);

    /// <summary>How much longer it may take, at random, and nothing unless set. UDP packets may then overtake each other.</summary>
    public TimeSpan Jitter
    {
        get;
        init => field = NotNegative(value);
    }

    /// <summary>How many of a hundred packets are lost, 99 at most, and none unless set. What TLS loses is sent again, which takes it longer and longer.</summary>
    public int LossPercent
    {
        get;
        init => field = Percent(value, most: 99);
    }

    /// <summary>How many of a hundred UDP packets arrive twice, and none unless set.</summary>
    public int TwicePercent
    {
        get;
        init => field = Percent(value);
    }

    /// <summary>Whether UDP passes at all, as it does unless set. Without it a client stays on TLS.</summary>
    public bool PassesUdp { get; init; } = true;

    /// <summary>The largest UDP packet that passes, in bytes without its headers, and any unless set. A full one of this library's has 1,200.</summary>
    public int LargestPacket { get; init; } = int.MaxValue;

    /// <summary>Whether anything passes, as it does unless set.</summary>
    public bool IsUp { get; init; } = true;

    /// <summary>How many bytes pass in a second, each way, UDP packets without their headers, and any number unless set. What comes faster waits for its turn.</summary>
    public int? BytesPerSecond
    {
        get;
        init
        {
            if (value is { } perSecond)
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(perSecond, nameof(value));
            field = value;
        }
    }

    /// <summary>How many bytes may wait for their turn each way, besides what is being sent, 64 KiB unless set. Counts only with <see cref="BytesPerSecond"/>. A UDP packet that finds no room is lost, and TLS writes no more until there is some.</summary>
    public int QueueBytes
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    } = 64 << 10;

    internal long DelayBy(SimRandom random) => Delay.Ticks + random.Below(Jitter.Ticks + 1);

    static int Percent(int value, int most = 100)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, most);
        return value;
    }

    static TimeSpan NotNegative(TimeSpan value)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
        return value;
    }
}

/// <summary>A client's device: where it is, and what its network is like.</summary>
public sealed class SimDevice
{
    readonly SimNetwork network;

    internal SimDevice(SimNetwork network, SimPath path, SimRandom random)
    {
        (this.network, Random) = (network, random);
        (Up, Down) = (OpenLine(), OpenLine());
        Path = path;
        Host = network.NewHost();
    }

    internal SimNetwork Network => network;
    internal UInt128 Host { get; private set; }
    internal SimRandom Random { get; }

    // Whatever its clients send and receive shares them.
    internal SimLine Up { get; private set; }
    internal SimLine Down { get; private set; }

    SimLine OpenLine() => new(() => network.Now, network.At, () => Path, Random);

    // Rises when what was opened before is cut off.
    internal int Attachment { get; private set; }

    // Rises when a router gives the same sockets other ports.
    internal int Mapping { get; private set; }

    /// <summary>What its network is like now. It may change at any time: UDP packets on their way are lost if it is down when they would arrive, and TLS sends its own again.</summary>
    public SimPath Path
    {
        get;
        set
        {
            field = value;
            Up.Look();
            Down.Look();
        }
    }

    /// <summary>The address others see it at.</summary>
    public IPAddress Address => new NetAddress(Host, 0).ToEndPoint().Address;

    /// <summary>Moves it onto another network, with another address. Everything opened before is cut off.</summary>
    /// <param name="path">What the new network is like, or null for one like the last.</param>
    public void Roam(SimPath? path = null)
    {
        Host = network.NewHost();
        Attachment++;
        (Up, Down) = (OpenLine(), OpenLine());
        Path = path ?? Path;
    }

    /// <summary>Has its router forget who is who: its open UDP sockets show other ports from now on, and what it has on TLS is dead without knowing.</summary>
    public void Remap() => Mapping++;
}
