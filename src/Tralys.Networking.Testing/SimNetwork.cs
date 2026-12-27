using System.Net;
using System.Net.Sockets;
using Tralys.Networking.Endpoints;
using Tralys.Networking.Links;
using Tralys.Networking.Packets;
using Tralys.Networking.Udp;

namespace Tralys.Networking.Testing;

/// <summary>A network in memory. Whole servers and clients run on it unchanged but for TLS, which is left out: its signatures are random. The same seed and the same calls give the same run, and what one device does changes no other's luck. One thread at a time uses it: whoever pumps its servers, all their workers and its clients also moves the clock and calls <see cref="Deliver"/>. Never park there, since that waits in real time while nothing moves.</summary>
public sealed class SimNetwork
{
    const string ServerAddress = "10.255.0.1";
    const int FirstPort = 20_000;
    const int LastPort = 65_535;
    const long Second = TimeSpan.TicksPerSecond;

    // One packet takes about this much of what TLS sends, and a sender has ten of them out before it hears back.
    const int SegmentBytes = 1_400;
    internal const int FirstWindow = 10 * SegmentBytes;

    readonly TimeProvider time;
    readonly TimeProvider dialTime;
    readonly Func<TimeSpan> stoodStill;
    readonly SimRandom random;
    readonly Lock inUse = new();
    readonly PriorityQueue<Action, (long At, long Order)> onTheWay = new();
    readonly Dictionary<int, SimAcceptor> acceptors = [];
    readonly Dictionary<int, ServerPort> serverPorts = [];
    readonly Dictionary<NetAddress, DevicePort> devicePorts = [];
    volatile bool wasShared;
    long order;
    int nextHost = 1;
    int nextPort = FirstPort;

    /// <summary>Makes a network with nobody on it.</summary>
    /// <param name="seed">What every random thing is drawn from.</param>
    /// <param name="time">The clock everybody uses, for example a <see cref="SimTime"/>. However far it goes at once, that is time everybody had, but for what a <see cref="SimTime"/> calls a pause.</param>
    public SimNetwork(ulong seed, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        random = new SimRandom(seed);
        this.time = time;
        dialTime = new DialTime(this);
        stoodStill = time is SimTime sim ? () => sim.StoodStill : static () => TimeSpan.Zero;
    }

    internal long Now => time.GetElapsedTime(0).Ticks;

    /// <summary>How long until something arrives, or null when nothing is on its way.</summary>
    public TimeSpan? UntilNext =>
        onTheWay.TryPeek(out _, out var next)
            ? TimeSpan.FromTicks(Math.Max(0, next.At - Now))
            : null;

    /// <summary>Puts a server on this network. One that is disposed and made anew at the ports it had stands for one that restarted: nobody was told, and what clients send reaches the new one.</summary>
    /// <param name="options">Its options.</param>
    /// <param name="names">The host names clients may dial it by, besides its address. Whoever dials another finds nobody, as where a name leads nowhere.</param>
    /// <returns>The same, for this network, this clock and this seed, without a certificate, since there is no TLS, and without other ports to publish, since nothing stands in between.</returns>
    /// <exception cref="ArgumentException">The server asks its clients for certificates, and without TLS nobody can show one.</exception>
    public NetServerOptions Attach(NetServerOptions options, params IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(names);
        Checks.That(
            options.ClientRoots is null,
            nameof(options.ClientRoots),
            "asks for certificates, and on a simulated network nobody can show one"
        );
        return options with
        {
            Certificate = null,
            PublishedUdpPorts = null,
            Time = time,
            StoodStill = stoodStill,
            Network = new ServerNetwork(this, names),
            Entropy = random.Fork().Fill,
        };
    }

    /// <summary>Puts a client on a device of this network.</summary>
    /// <param name="options">Its options.</param>
    /// <param name="device">Where it runs.</param>
    /// <param name="guessesPauses">Whether it has to guess, as on a real machine, that it stood still whenever it was not pumped for a while. Else it knows of every <see cref="SimTime.Pause"/>, and takes all other time for time it had.</param>
    /// <returns>The same, for this network, this clock and this seed.</returns>
    /// <exception cref="ArgumentException"><paramref name="device"/> is of another network.</exception>
    public NetClientOptions Attach(
        NetClientOptions options,
        SimDevice device,
        bool guessesPauses = false
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(device);
        Checks.That(device.Network == this, nameof(device), "is of another network");
        return options with
        {
            Time = time,
            StoodStill = guessesPauses ? null : stoodStill,
            Network = new DeviceNetwork(this, device),
            Entropy = device.Random.Fork().Fill,
        };
    }

    /// <summary>Adds a device for clients to run on.</summary>
    /// <param name="path">What its network is like.</param>
    public SimDevice AddDevice(SimPath? path = null) =>
        new(this, path ?? new SimPath(), random.Fork());

    /// <summary>Delivers everything due by now, in order. Call it after each move of the clock, and again for as long as it or any pump has moved something.</summary>
    /// <returns>Whether there was anything.</returns>
    /// <exception cref="InvalidOperationException">Two threads used this network at once, now or earlier.</exception>
    public bool Deliver()
    {
        if (wasShared)
            throw Shared();
        using var use = Use();
        // Under a context or a scheduler of the caller's, a dial would go on on another thread.
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            if (TaskScheduler.Current == TaskScheduler.Default)
                return DeliverDue();
            var delivering = new Task<bool>(DeliverDue);
            delivering.RunSynchronously(TaskScheduler.Default);
            return delivering.GetAwaiter().GetResult();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    bool DeliverDue()
    {
        var hasDelivered = false;
        while (onTheWay.TryPeek(out var action, out var next) && next.At <= Now)
        {
            onTheWay.Dequeue();
            action();
            hasDelivered = true;
        }
        return hasDelivered;
    }

    internal void At(long when, Action action)
    {
        using var use = Use();
        onTheWay.Enqueue(action, (when, order++));
    }

    // Whoever finds it in use may be a worker whose fault ends one connection and is told to nobody, so Deliver says it too.
    internal Turn Use()
    {
        if (inUse.TryEnter())
            return new Turn(inUse);
        wasShared = true;
        throw Shared();
    }

    static InvalidOperationException Shared() =>
        new(
            "two threads used a simulated network at once: pump its servers and clients, move its clock and deliver on one thread"
        );

    internal readonly ref struct Turn(Lock inUse) : IDisposable
    {
        public void Dispose() => inUse.Exit();
    }

    internal static long DelayOn(SimDevice device) =>
        device.Path.Delay.Ticks + device.Random.Below(device.Path.Jitter.Ticks + 1);

    // How long until what TLS sends is through. TCP sends again what was lost after a while, and each time waits twice as long.
    internal static long ResentOn(SimDevice device, int bytes, long firstWait)
    {
        if (device.Path.LossPercent == 0)
            return 0;
        var waited = 0L;
        var wait = firstWait;
        for (
            var left = Lost(device, 1 + (bytes / SegmentBytes));
            left > 0;
            left = Lost(device, left)
        )
        {
            waited += wait;
            wait = Math.Min(2 * wait, LongestWait);
        }
        return waited;
    }

    static int Lost(SimDevice device, int packets)
    {
        var lost = 0;
        for (var i = 0; i < packets; i++)
            if (device.Random.Below(100) < device.Path.LossPercent)
                lost++;
        return lost;
    }

    internal const long LongestWait = 120 * Second;

    internal static long FirstWait(SimDevice device) =>
        Math.Max(Second / 5, 2 * device.Path.Delay.Ticks);

    // Every port is given once before any is given again.
    int NextPort(UInt128 host)
    {
        for (var tries = FirstPort; tries <= LastPort; tries++)
        {
            var port = nextPort;
            nextPort = port == LastPort ? FirstPort : port + 1;
            var isTaken =
                host == ServerHost
                    ? acceptors.ContainsKey(port) || serverPorts.ContainsKey(port)
                    : devicePorts.ContainsKey(new NetAddress(host, (ushort)port));
            if (!isTaken)
                return port;
        }
        throw new InvalidOperationException("no port is free");
    }

    // Each on a network of its own, since a server counts by network too.
    internal UInt128 NewHost() =>
        ((UInt128)0xFFFF << 32) | (uint)((10 << 24) + (nextHost++ << 8) + 1);

    // UDP between a device and a server, either way.
    void Carry(SimDevice device, int attachment, byte[] packet, Action arrive)
    {
        var path = device.Path;
        if (
            attachment != device.Attachment
            || !path.IsUp
            || !path.PassesUdp
            || packet.Length > path.LargestPacket
            || device.Random.Below(100) < path.LossPercent
        )
            return;
        for (
            var copies = device.Random.Below(100) < path.TwicePercent ? 2 : 1;
            copies > 0;
            copies--
        )
            At(
                Now + DelayOn(device),
                () =>
                {
                    if (
                        attachment == device.Attachment
                        && device.Path is { IsUp: true, PassesUdp: true }
                    )
                        arrive();
                }
            );
    }

    sealed class ServerNetwork(SimNetwork network, IReadOnlyList<string> names) : IServerNetwork
    {
        public IUdpPort OpenUdp(NetServerOptions options, int worker)
        {
            var port = options.UdpPorts[worker];
            return new ServerPort(network, port == 0 ? network.NextPort(network.ServerHost) : port);
        }

        public IAcceptor Listen(NetServerOptions options, Door door) =>
            new SimAcceptor(network, options.Listen, names, door);
    }

    sealed class DeviceNetwork(SimNetwork network, SimDevice device) : IClientNetwork
    {
        public IPAddress? SourceTo(NetAddress to) => to.IsV4 ? device.Address : null;

        public IUdpPort OpenUdp(IPAddress source, int bufferBytes) =>
            new DevicePort(network, device, network.NextPort(device.Host));

        public Task<Dialled> Dial(
            NetEndpoint server,
            NetClientOptions options,
            CancellationToken stop
        )
        {
            server.Validate();
            return DialRounds.Run(
                $"{server.Host}:{server.Port}",
                options with
                {
                    Time = network.dialTime,
                },
                (_, stop) => Open(server, stop),
                stop
            );
        }

        // TCP and TLS take three round trips, and a full server closes without a word.
        Task<Dialled> Open(NetEndpoint server, CancellationToken stop)
        {
            var opening = new TaskCompletionSource<Dialled>();
            stop.Register(() => opening.TrySetCanceled(stop));
            var attachment = device.Attachment;
            var oneWay = DelayOn(device);
            var resent = ResentOn(device, 0, Second);
            for (var step = 0; step < 4; step++)
                resent += ResentOn(device, 0, FirstWait(device));
            network.At(network.Now + (5 * oneWay) + resent, Enter);
            return opening.Task;

            void Enter()
            {
                if (opening.Task.IsCompleted)
                    return;
                if (
                    attachment != device.Attachment
                    || !device.Path.IsUp
                    || !network.acceptors.TryGetValue(server.Port, out var acceptor)
                    || !acceptor.IsFoundAt(server.Host)
                    || !acceptor.TryTakeIn(device, attachment, out var near)
                )
                {
                    opening.TrySetException(
                        new IOException("nobody is there, or there is no room")
                    );
                    return;
                }
                var at = NetAddress.From(acceptor.LocalEndPoint);
                network.At(
                    network.Now + oneWay,
                    () =>
                    {
                        if (!opening.TrySetResult(new Dialled(near, at, null)))
                            near.Dispose();
                    }
                );
            }
        }
    }

    sealed class SimAcceptor : IAcceptor
    {
        readonly SimNetwork network;
        readonly IReadOnlyList<string> names;
        readonly Door door;

        public SimAcceptor(
            SimNetwork network,
            IPEndPoint listen,
            IReadOnlyList<string> names,
            Door door
        )
        {
            (this.network, this.names, this.door) = (network, names, door);
            var port = listen.Port == 0 ? network.NextPort(network.ServerHost) : listen.Port;
            LocalEndPoint = new IPEndPoint(IPAddress.Parse(ServerAddress), port);
            if (!network.acceptors.TryAdd(port, this))
                throw new SocketException((int)SocketError.AddressAlreadyInUse);
        }

        public IPEndPoint LocalEndPoint { get; }

        public bool IsFoundAt(string host) =>
            host == ServerAddress || names.Contains(host, StringComparer.OrdinalIgnoreCase);

        public bool TryTakeIn(SimDevice device, int attachment, out SimStream near)
        {
            var (client, server) = (
                new SimStream(network, device, attachment),
                new SimStream(network, device, attachment)
            );
            (client.Peer, server.Peer, near) = (server, client, client);
            var address = new NetAddress(device.Host, (ushort)network.NextPort(device.Host));
            if (door.TryEnter(address, server.Dispose, hasSpoken: true) is not { } admission)
                return false;
            // A full server has come through TLS by the time it knows, and hangs up then.
            if (!door.Accept(new Accepted(server, admission, Entropy: device.Random.Fork().Fill)))
            {
                admission.Leave();
                server.Dispose();
            }
            return true;
        }

        // The port is free from now on, and whoever dials finds nobody there.
        public void Dispose()
        {
            if (network.acceptors.GetValueOrDefault(LocalEndPoint.Port) == this)
                network.acceptors.Remove(LocalEndPoint.Port);
        }
    }

    // The caller's clock, but its timers go off in Deliver, or a dial would go on wherever that clock has them go off.
    sealed class DialTime(SimNetwork network) : TimeProvider
    {
        public override long TimestampFrequency => network.time.TimestampFrequency;

        public override long GetTimestamp() => network.time.GetTimestamp();

        public override DateTimeOffset GetUtcNow() => network.time.GetUtcNow();

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = new SimTimer(() => network.Now, network.At, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }
    }

    abstract class SimPort(SimNetwork network, int port) : IUdpPort
    {
        readonly Queue<(byte[] Packet, NetAddress From)> arrived = new();

        protected SimNetwork Network { get; } = network;

        public int Port { get; } = port;

        public bool IsDead => false;

        public bool Wait(int microseconds) => arrived.Count > 0;

        public void Arrive(byte[] packet, NetAddress from) => arrived.Enqueue((packet, from));

        public bool TryReceive(Span<byte> target, out int length, out NetAddress sender)
        {
            using var use = Network.Use();
            (length, sender) = (0, default);
            if (!arrived.TryDequeue(out var next))
                return false;
            next.Packet.CopyTo(target);
            (length, sender) = (next.Packet.Length, next.From);
            return true;
        }

        public SocketError Send(ReadOnlySpan<byte> run, NetAddress target)
        {
            using var use = Network.Use();
            for (; !run.IsEmpty; run = run[Math.Min(run.Length, ShortPacket.Datagram)..])
                SendOne(run[..Math.Min(run.Length, ShortPacket.Datagram)].ToArray(), target);
            return SocketError.Success;
        }

        protected abstract void SendOne(byte[] packet, NetAddress target);

        public virtual void Dispose() => arrived.Clear();
    }

    sealed class ServerPort : SimPort
    {
        readonly NetAddress self;

        public ServerPort(SimNetwork network, int port)
            : base(network, port)
        {
            self = new NetAddress(network.ServerHost, (ushort)port);
            if (!network.serverPorts.TryAdd(port, this))
                throw new SocketException((int)SocketError.AddressAlreadyInUse);
        }

        protected override void SendOne(byte[] packet, NetAddress target)
        {
            if (Network.devicePorts.TryGetValue(target, out var port) && port.IsShown)
                Network.Carry(
                    port.Device,
                    port.Attachment,
                    packet,
                    () => port.Arrive(packet, self)
                );
        }

        public override void Dispose()
        {
            Network.serverPorts.Remove(Port);
            base.Dispose();
        }
    }

    sealed class DevicePort(SimNetwork network, SimDevice device, int port) : SimPort(network, port)
    {
        int mapping = -1;
        NetAddress shown;

        public SimDevice Device => device;
        public int Attachment { get; } = device.Attachment;

        public bool IsShown => mapping == device.Mapping;

        protected override void SendOne(byte[] packet, NetAddress target)
        {
            var from = Show();
            Network.Carry(
                device,
                Attachment,
                packet,
                () =>
                {
                    if (Network.serverPorts.TryGetValue(target.Port, out var server))
                        server.Arrive(packet, from);
                }
            );
        }

        // The address a router shows for this socket, another one after each time it forgot.
        NetAddress Show()
        {
            if (IsShown)
                return shown;
            mapping = device.Mapping;
            Network.devicePorts.Remove(shown);
            shown = new NetAddress(device.Host, (ushort)Network.NextPort(device.Host));
            Network.devicePorts[shown] = this;
            return shown;
        }

        public override void Dispose()
        {
            Network.devicePorts.Remove(shown);
            base.Dispose();
        }
    }

    UInt128 ServerHost { get; } =
        NetAddress.From(new IPEndPoint(IPAddress.Parse(ServerAddress), 0)).Host;
}
