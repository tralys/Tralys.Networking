using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Tralys.Networking.Endpoints;
using Tralys.Networking.Links;
using Tralys.Networking.Packets;
using Tralys.Networking.Udp;

namespace Tralys.Networking.Testing;

// Whatever one client sends and receives, and when it is due. Any thread.
sealed class BadLine : IClientNetwork
{
    const int MostPerLook = 1_024;

    // TCP and TLS take three round trips, of which the last way back comes once the server is reached.
    const int CrossingsToOpen = 5;

    readonly BadNetwork network;
    readonly IClientNetwork inner;
    readonly TimeProvider time;
    readonly ITimer timer;
    readonly SimRandom random;
    readonly SimLine up;
    readonly SimLine down;
    readonly Lock inside = new();
    readonly PriorityQueue<Action, (long At, long Order)> onTheWay = new();
    readonly List<TaskCompletionSource> wantUp = [];
    readonly List<TaskCompletionSource> woken = [];
    readonly byte[] incoming = new byte[ShortPacket.LargestReceived];
    long order;
    long looksAt = long.MaxValue;
    int unpumped;

    public BadLine(BadNetwork network, NetClientOptions options)
    {
        (this.network, inner, time) = (network, options.Network, options.Time);
        var seed = 0UL;
        options.Entropy(MemoryMarshal.AsBytes(new Span<ulong>(ref seed)));
        random = new SimRandom(seed);
        (up, down) = (OpenLine(), OpenLine());
        timer = time.CreateTimer(
            _ => OnTimer(),
            null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan
        );
    }

    SimLine OpenLine() => new(() => Now, At, () => Path, random);

    public SimPath Path => network.Path;

    long Now => time.GetElapsedTime(0).Ticks;

    public long DrawDelay() => Path.DelayBy(random);

    // Until it is disposed nobody else is inside. Never taken twice by one thread.
    public Turn Take()
    {
        inside.Enter();
        return new Turn(this);
    }

    public readonly ref struct Turn(BadLine line) : IDisposable
    {
        public void Dispose() => line.Leave();
    }

    // Whoever is woken runs outside, since it may call anything.
    void Leave()
    {
        TaskCompletionSource[] told;
        try
        {
            MoveDue();
            Arm();
        }
        finally
        {
            told = [.. woken];
            woken.Clear();
            inside.Exit();
        }
        foreach (var one in told)
            one.TrySetResult();
    }

    public void Wake(TaskCompletionSource waiting) => woken.Add(waiting);

    public void WakeOnceUp(TaskCompletionSource waiting) => wantUp.Add(waiting);

    public void At(long when, Action action) => onTheWay.Enqueue(action, (when, order++));

    public void OnPathChanged()
    {
        using var turn = Take();
        up.Look();
        down.Look();
        if (!Path.IsUp)
            return;
        woken.AddRange(wantUp);
        wantUp.Clear();
    }

    void MoveDue()
    {
        while (onTheWay.TryPeek(out var action, out var next) && next.At <= Now)
        {
            onTheWay.Dequeue();
            action();
        }
    }

    // While something is on its way that no pump looks after, such as a link or a closed port's last packets.
    public void CountUnpumped(int more)
    {
        using var turn = Take();
        unpumped += more;
    }

    // Packets of an open port need no timer: a client looks at its ports whenever it is pumped or parked.
    void Arm()
    {
        if (unpumped == 0 || !onTheWay.TryPeek(out _, out var next) || next.At >= looksAt)
            return;
        looksAt = next.At;
        var wait = TimeSpan.FromTicks(Math.Max(0, next.At - Now));
        timer.Change(
            TimeSpan.FromMilliseconds(Micros.ToMilliseconds(wait)),
            Timeout.InfiniteTimeSpan
        );
    }

    void OnTimer()
    {
        using var turn = Take();
        looksAt = long.MaxValue;
    }

    public string NameOf(NetEndpoint server) => inner.NameOf(server);

    public IPAddress? SourceTo(NetAddress to) => inner.SourceTo(to);

    public void Check(NetEndpoint server) => inner.Check(server);

    public IUdpPort? OpenUdp(IPAddress source, int bufferBytes) =>
        inner.OpenUdp(source, bufferBytes) is { } port ? new HeldPort(this, port) : null;

    public Task<Dialled> Dial(NetEndpoint server, NetClientOptions options, CancellationToken stop)
    {
        Check(server);
        return DialLate(server, options, stop);
    }

    async Task<Dialled> DialLate(
        NetEndpoint server,
        NetClientOptions options,
        CancellationToken stop
    )
    {
        CountUnpumped(1);
        try
        {
            for (var crossing = 0; crossing < CrossingsToOpen; crossing++)
                await Cross(crossing % 2 == 0 ? up : down, stop).ConfigureAwait(false);
            var dialled = await inner.Dial(server, options, stop).ConfigureAwait(false);
            try
            {
                await Cross(down, stop).ConfigureAwait(false);
            }
            catch
            {
                dialled.Transport.Dispose();
                throw;
            }
            return dialled with { Transport = new HeldLink(this, up, down, dialled.Transport) };
        }
        finally
        {
            CountUnpumped(-1);
        }
    }

    async Task Cross(SimLine way, CancellationToken stop)
    {
        var nothing = new HeldBytes(this, way);
        nothing.End();
        await nothing.TakeAsync(default).AsTask().WaitAsync(stop).ConfigureAwait(false);
    }

    sealed class HeldPort(BadLine line, IUdpPort port) : IUdpPort
    {
        readonly Queue<(byte[] Packet, NetAddress From)> arrived = new();

        // The system's word on a packet that was held comes too late for its own sender.
        SocketError refused;

        // On a path that got faster meanwhile, closing overtakes what was sent before.
        bool isClosed;

        public int Port => port.Port;

        public bool IsDead => port.IsDead;

        public bool Wait(int microseconds)
        {
            ArgumentOutOfRangeException.ThrowIfNotEqual(microseconds, 0);
            using var turn = line.Take();
            Read();
            return arrived.Count > 0;
        }

        public bool TryReceive(Span<byte> target, out int length, out NetAddress sender)
        {
            using var turn = line.Take();
            if (arrived.Count == 0)
                Read();
            (length, sender) = (0, default);
            if (!arrived.TryDequeue(out var next))
                return false;
            next.Packet.CopyTo(target);
            (length, sender) = (next.Packet.Length, next.From);
            return true;
        }

        void Read()
        {
            for (
                var left = MostPerLook;
                left > 0 && port.TryReceive(line.incoming, out var length, out var from);
                left--
            )
            {
                if (length == 0)
                    continue;
                var packet = line.incoming.AsSpan(0, length).ToArray();
                line.down.Carry(length, () => arrived.Enqueue((packet, from)));
            }
            line.MoveDue();
        }

        public SocketError Send(ReadOnlySpan<byte> run, NetAddress target)
        {
            using var turn = line.Take();
            for (; !run.IsEmpty; run = run[Math.Min(run.Length, ShortPacket.Datagram)..])
            {
                var packet = run[..Math.Min(run.Length, ShortPacket.Datagram)].ToArray();
                line.up.Carry(packet.Length, () => SendOne(packet, target));
            }
            line.MoveDue();
            (var said, refused) = (refused, SocketError.Success);
            return said;
        }

        void SendOne(byte[] packet, NetAddress target)
        {
            if (!isClosed && port.Send(packet, target) is var said and not SocketError.Success)
                refused = said;
        }

        // Once all it has sent is through, or a goodbye would be lost.
        public void Dispose()
        {
            using var turn = line.Take();
            line.unpumped++;
            line.up.Enter(
                0,
                through => line.At(through + line.Path.Delay.Ticks + line.Path.Jitter.Ticks, Close)
            );
        }

        void Close()
        {
            line.unpumped--;
            isClosed = true;
            port.Dispose();
        }
    }
}
