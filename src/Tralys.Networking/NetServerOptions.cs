using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Tralys.Networking.Boundary;
using Tralys.Networking.Endpoints;

namespace Tralys.Networking;

/// <summary>How a <see cref="NetServer"/> is set up.</summary>
public sealed record NetServerOptions
{
    const int UsualReceivedBytes = 8 << 20;
    const long UsualSendMemory = 768L << 20;
    const long UsualReceiveMemory = 256L << 20;
    const int LeastResetKey = 32;

    readonly int? receivedBytes;
    readonly long? sendMemory;
    readonly long? receiveMemory;

    /// <summary>The address and TCP port clients log in on, over TLS. Port 0 takes any free one, see <see cref="NetServer.LocalEndPoint"/>.</summary>
    public required IPEndPoint Listen { get; init; }

    /// <summary>How many threads serve connections, 1 to 64. The application starts them, and each calls <see cref="NetServer.PumpWorker"/> with a number of its own.</summary>
    public int Workers { get; init; } = 1;

    /// <summary>One UDP port for each worker, or none to stay on TLS. Port 0 takes any free one.</summary>
    public IReadOnlyList<ushort> UdpPorts { get; init; } = [];

    /// <summary>The addresses the UDP ports are opened on, at most one of IPv4 and one of IPv6, when they are not <see cref="Listen"/>'s. A family without one is served where <see cref="Listen"/> serves it. A machine with several addresses of one family has to name the one clients dial, or those who dial another stay on TLS. In a container leave them out: the host translates the address, and the public one cannot be opened there.</summary>
    public IReadOnlyList<IPAddress> UdpAddresses { get; init; } = [];

    /// <summary>The UDP ports clients are told, where a router or container publishes others than <see cref="UdpPorts"/>.</summary>
    public IReadOnlyList<ushort>? PublishedUdpPorts { get; init; }

    /// <summary>The server's certificate with its private key. Without one the server makes its own, which only clients on the same machine accept. The application disposes it, after the server.</summary>
    public X509Certificate2? Certificate { get; init; }

    /// <summary>What lies between the certificate and its root.</summary>
    public X509Certificate2Collection? Intermediates { get; init; }

    /// <summary>When set, only clients with a certificate from one of these roots get in, and <see cref="Connection.CertifiedName"/> says who they are.</summary>
    public X509Certificate2Collection? ClientRoots { get; init; }

    /// <summary>Hashes of whatever both sides must agree on, such as the application's messages. At most eight. A client with others, or in another order, is refused with <see cref="NetReason.Outdated"/>.</summary>
    public IReadOnlyList<ulong> Fingerprints { get; init; } = [];

    /// <summary>What a client with other fingerprints is told, for a person to read. Cut off after 512 bytes of UTF-8.</summary>
    public string OutdatedText { get; init; } = "";

    /// <summary>Looks at a client's hello once its fingerprints agree, and refuses it by returning why, or lets it in with null. Runs on a worker's thread, whose other connections wait meanwhile. What it throws ends the login and goes to <see cref="Faulted"/>.</summary>
    public Func<ClientHello, Refusal?>? Judge { get; init; }

    /// <summary>What a client may hold until <see cref="Connection.Admit"/>. Unless set, a window of 16 KiB, messages of up to 8 KiB, and a queue of 128 KiB. A client sends nothing larger until the server's application has answered it, for it cannot tell when it was admitted.</summary>
    public NetLimits BeforeLogin { get; init; } = new(16 << 10, 8 << 10, 128 << 10);

    /// <summary>What it may hold after, no less than <see cref="BeforeLogin"/>. Unless set, a window of 256 KiB, messages of up to 64 KiB, and a queue of 2 MiB.</summary>
    public NetLimits AfterLogin { get; init; } = new(256 << 10, 64 << 10, 2 << 20);

    /// <summary>The most connections at once, 8,192 unless set.</summary>
    public int MaxConnections { get; init; } = 8_192;

    /// <summary>How many may be connected without having logged in, which <see cref="Connection.Admit"/> says they have. Unless set, 4,096 in all, 256 from a network, 16 from a subscriber.</summary>
    public GateLimits NotLoggedIn { get; init; } = new(4_096, 256, 16);

    /// <summary>How many of those may not even have said hello. Unless set, 1,024 in all, 128 from a network, 16 from a subscriber.</summary>
    public GateLimits Handshaking { get; init; } = new(1_024, 128, 16);

    /// <summary>How many TLS handshakes compute at once. Unless set, a quarter of the processors.</summary>
    public int ComputingHandshakes { get; init; } = Math.Max(1, Environment.ProcessorCount / 4);

    /// <summary>What all connections together may keep waiting to be sent, in bytes. Each has 8 KiB of it to itself and shares the rest, so with larger messages, or many of them on their way, a crowd needs more. Unless set, 768 MiB, or more where <see cref="MaxConnections"/> or <see cref="AfterLogin"/> needs it.</summary>
    public long SendMemory
    {
        get => sendMemory ?? Math.Max(UsualSendMemory, LeastSendMemory);
        init => sendMemory = value;
    }

    /// <summary>What all connections together may have sent us that the loop has not read, in bytes. Unless set, 256 MiB, or more where <see cref="MaxConnections"/>, <see cref="AfterLogin"/> or <see cref="Workers"/> needs it.</summary>
    public long ReceiveMemory
    {
        get => receiveMemory ?? Math.Max(UsualReceiveMemory, LeastReceiveMemory);
        init => receiveMemory = value;
    }

    /// <summary>How many messages of each worker may wait for the loop, 8,192 unless set. The rest wait in the connections' windows.</summary>
    public int ReceivedMessages { get; init; } = 8_192;

    /// <summary>How many bytes of them, a power of two. Unless set, 8 MiB, or more where two of the largest messages need it. Taken from memory for each worker as the server is made.</summary>
    public int ReceivedBytes
    {
        get => receivedBytes ?? Math.Max(UsualReceivedBytes, LeastReceivedBytes);
        init => receivedBytes = value;
    }

    /// <summary>How long a client is not heard before its connection is Down, 15 seconds unless set. From 10 seconds, or a slow connection would be given up before it can find another way, to 24 hours, for a debugger that holds one side overnight. Clients learn it as they log in and wait five seconds longer, see <see cref="Connection.SilenceLimit"/>. A player who vanished holds a connection, and what was appended for it, for as long.</summary>
    public TimeSpan SilenceLimit { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>A secret with which a server that restarted tells the clients of the one before, on UDP, that their connections are gone. They are then Down at once with <see cref="DownCause.Forgotten"/>, rather than after <see cref="Connection.SilenceLimit"/>. At least 32 bytes from a random generator, kept where the next start finds them, and none unless set: then nobody is told. It works only where <see cref="UdpPorts"/> names the ports. <b>Each server needs a key of its own</b>: whoever has the key can end every connection whose packets they see, and a second server with the same key hands out what ends the connections of the first to anybody who asks (RFC 9000 §10.3.2 and §21.11).</summary>
    public ReadOnlyMemory<byte> ResetKey { get; init; }

    /// <summary>The size in bytes of each UDP socket's buffers, 8 MiB unless set. The system may grant less, which is logged.</summary>
    public int SocketBuffer { get; init; } = 8 << 20;

    /// <summary>The clock, for tests to replace.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Told what somebody running the server should know. Called on any thread, and must not wait or throw.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>Told of a fault that ended one connection and no other. Called on any thread, and must not wait or throw.</summary>
    public Action<Exception>? Faulted { get; init; }

    internal long SilenceLimitMicros => SilenceLimit.Ticks / TimeSpan.TicksPerMicrosecond;
    internal Func<TimeSpan>? StoodStill { get; init; }
    internal EntropySource Entropy { get; init; } = RandomNumberGenerator.Fill;
    internal IServerNetwork Network { get; init; } = SystemNetwork.Instance;

    // IPv4's before IPv6's. IPv6's any address alone stands for both families.
    internal IPEndPoint[] UdpEndPoints(int worker)
    {
        IPAddress?[] addresses =
            UdpAddresses.Count == 0
                ? [Listen.Address]
                :
                [
                    UdpAddressOf(AddressFamily.InterNetwork),
                    UdpAddressOf(AddressFamily.InterNetworkV6),
                ];
        return
        [
            .. addresses
                .OfType<IPAddress>()
                .Select(address => new IPEndPoint(address, UdpPorts[worker])),
        ];
    }

    IPAddress? UdpAddressOf(AddressFamily family)
    {
        if (UdpAddresses.FirstOrDefault(one => one.AddressFamily == family) is { } named)
            return named;
        var isAny = Listen.Address.Equals(IPAddress.IPv6Any);
        if (isAny && family == AddressFamily.InterNetwork)
            return IPAddress.Any;
        return Listen.Address.AddressFamily == family && (!isAny || Socket.OSSupportsIPv6)
            ? Listen.Address
            : null;
    }

    // In whole blocks, as it is counted: one full queue beside everybody's own blocks.
    long LeastSendMemory =>
        (((long)MaxConnections * LoopSide<Hardware>.BlocksForAnybody) + BlocksOf(AfterLogin.Queue))
        * Block.Size;

    // Each worker has an equal share: a block for each of its connections, and one full window.
    long LeastReceiveMemory =>
        Workers
        * (long)Block.Size
        * (((MaxConnections - 1L) / Math.Max(1, Workers)) + 1 + BlocksOf(AfterLogin.Window));

    static long BlocksOf(int bytes) => (bytes + Block.Size - 1L) / Block.Size;

    int LeastReceivedBytes =>
        (int)BitOperations.RoundUpToPowerOf2(2 * (uint)AfterLogin.LargestMessage);

    /// <summary>Throws when a setting cannot work, as <see cref="NetServer"/>'s constructor does.</summary>
    /// <exception cref="ArgumentException">It names the setting.</exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Listen);
        ArgumentNullException.ThrowIfNull(UdpPorts);
        ArgumentNullException.ThrowIfNull(UdpAddresses);
        ArgumentNullException.ThrowIfNull(Fingerprints);
        ArgumentNullException.ThrowIfNull(Time);
        ArgumentOutOfRangeException.ThrowIfLessThan(Workers, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Workers, LoopSide<Hardware>.MostLanes);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConnections, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(ComputingHandshakes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(SocketBuffer, 1);
        Checks.That(
            UdpPorts.Count is 0 || UdpPorts.Count == Workers,
            nameof(UdpPorts),
            "needs one port for each worker, or none"
        );
        Checks.That(
            PublishedUdpPorts is null || PublishedUdpPorts.Count == UdpPorts.Count,
            nameof(PublishedUdpPorts),
            $"needs as many ports as {nameof(UdpPorts)}"
        );
        Checks.That(
            PublishedUdpPorts is null
                || (!PublishedUdpPorts.Contains((ushort)0) && AreApart(PublishedUdpPorts)),
            nameof(PublishedUdpPorts),
            "needs a port of its own for each worker, and 0 is none"
        );
        Checks.That(
            AreApart(UdpPorts.Where(port => port != 0)),
            nameof(UdpPorts),
            "names a port for two workers"
        );
        Checks.That(
            UdpAddresses.All(one => one is not null),
            nameof(UdpAddresses),
            "holds null, which is no address"
        );
        Checks.That(
            UdpAddresses.DistinctBy(one => one.AddressFamily).Count() == UdpAddresses.Count,
            nameof(UdpAddresses),
            "names two addresses of one family"
        );
        Checks.That(
            NetTiming.IsSilenceLimit(SilenceLimitMicros),
            nameof(SilenceLimit),
            "must be from 10 seconds to 24 hours"
        );
        Checks.That(
            ResetKey.IsEmpty || ResetKey.Length >= LeastResetKey,
            nameof(ResetKey),
            $"must be at least {LeastResetKey} random bytes, or none"
        );
        Checks.Fingerprints(Fingerprints);
        BeforeLogin.Validate(nameof(BeforeLogin));
        AfterLogin.Validate(nameof(AfterLogin));
        Checks.That(
            AfterLogin.Window >= BeforeLogin.Window
                && AfterLogin.LargestMessage >= BeforeLogin.LargestMessage
                && AfterLogin.Queue >= BeforeLogin.Queue,
            nameof(AfterLogin),
            $"is less than {nameof(BeforeLogin)}"
        );
        Checks.Received(ReceivedMessages, ReceivedBytes, AfterLogin.LargestMessage);
        Checks.That(
            SendMemory >= LeastSendMemory,
            nameof(SendMemory),
            $"must be at least {LeastSendMemory:N0} bytes, for {MaxConnections:N0} connections and one full queue"
        );
        Checks.That(
            ReceiveMemory >= LeastReceiveMemory,
            nameof(ReceiveMemory),
            $"must be at least {LeastReceiveMemory:N0} bytes, for {MaxConnections:N0} connections and one full window for each worker"
        );
        foreach (
            var (gates, name) in new[]
            {
                (NotLoggedIn, nameof(NotLoggedIn)),
                (Handshaking, nameof(Handshaking)),
            }
        )
            Checks.That(
                gates is { InAll: > 0, PerNetwork: > 0, PerSubscriber: > 0 },
                name,
                "lets nobody in"
            );
        Checks.That(
            ClientRoots is not { Count: 0 },
            nameof(ClientRoots),
            "holds no certificate, so nobody could get in"
        );
        Checks.Certificate(Certificate);
        Checks.That(
            Certificate is null || Certificate.NotAfter > Time.GetLocalNow(),
            nameof(Certificate),
            $"expired on {Certificate?.NotAfter.ToUniversalTime():u}"
        );
    }

    static bool AreApart(IEnumerable<ushort> ports)
    {
        var seen = new HashSet<ushort>();
        return ports.All(seen.Add);
    }
}
