using System.Net;
using System.Net.Sockets;
using Tralys.Networking.Spikes.Engine;
using Tralys.Networking.Spikes.SpeedControl;

namespace Tralys.Networking.Spikes.Workers;

sealed record Crowd(int Connections, long BytesPerSecond, long RoundTrip, double Loss);

sealed record WorkerReading(
    double Busy,
    double CpuBusy,
    double ThreadBusy,
    long Datagrams,
    long SendCalls,
    long Acks,
    long[] Drains,
    long Overruns
);

sealed record Reading(
    WorkerReading[] Workers,
    long Delivered,
    long Refused,
    long Dropped,
    double Seconds
)
{
    public double DatagramsPerSecond => Workers.Sum(w => w.Datagrams) / Seconds;
    public double AcksPerSecond => Workers.Sum(w => w.Acks) / Seconds;
}

sealed class WorkerSpike(Crowd crowd, int workers, bool offload)
{
    const int FirstWorkerCpu = 1;
    const int LoopCpu = 0;
    const int FirstClientCpu = 8;
    const int ClientThreads = 7;
    const long Warm = 3 * Clock.Second;
    const long TickEvery = Lane.FlushEvery;
    static readonly TimeSpan longestPause = TimeSpan.FromSeconds(5);

    readonly Crowd crowd = crowd;
    readonly bool offload = offload;
    volatile int phase;
    volatile bool stopping;
    long tick;
    long tickAt;
    long refused;
    Exception? fault;

    public Reading Run(int seconds)
    {
        Native.KeepProcessOff(FirstWorkerCpu, workers);
        var servers = new ServerWorker[workers];
        var clients = new ClientWorker[ClientThreads];
        for (var i = 0; i < ClientThreads; i++)
            clients[i] = new ClientWorker(this, FirstClientCpu + i);
        for (var i = 0; i < workers; i++)
            servers[i] = new ServerWorker(this, FirstWorkerCpu + i);
        for (var i = 0; i < crowd.Connections; i++)
        {
            var server = servers[i % workers];
            var client = clients[i / workers % ClientThreads];
            var address = new IPAddress([
                127,
                (byte)(1 + (i / 62_500)),
                (byte)(i / 250 % 250),
                (byte)(1 + (i % 250)),
            ]);
            var id = new Rng((ulong)i).Next();
            server.Add(id, (ulong)i, new IPEndPoint(address, client.Port));
            client.Add(id, (ulong)i, new IPEndPoint(IPAddress.Loopback, server.Port));
        }

        List<Thread> threads = [.. servers.Select(s => new Thread(() => Guard(s.Run)))];
        threads.AddRange(clients.Select(c => new Thread(() => Guard(c.Run))));
        threads.Add(new Thread(() => Guard(() => Loop([.. servers.SelectMany(s => s.Rings)]))));
        foreach (var thread in threads)
            thread.Start();
        Thread.Sleep((int)(Warm / Clock.Millisecond));

        int[] ports = [.. servers.Select(s => s.Port), .. clients.Select(c => c.Port)];
        var (dropped, delivered, began) = (
            Native.Drops(ports),
            clients.Sum(c => c.Delivered),
            Clock.Now
        );
        var refusedBefore = Volatile.Read(ref refused);
        phase = 1;
        Thread.Sleep(seconds * 1000);
        phase = 2;
        var took = (Clock.Now - began) / (double)Clock.Second;
        delivered = clients.Sum(c => c.Delivered) - delivered;
        dropped = Native.Drops(ports) - dropped;
        var refusedDuring = Volatile.Read(ref refused) - refusedBefore;
        SpinWait.SpinUntil(() => stopping || servers.All(s => s.HasRead), longestPause);
        stopping = true;
        foreach (var thread in threads)
            thread.Join();
        foreach (var worker in servers)
            worker.Dispose();
        foreach (var client in clients)
            client.Dispose();
        if (fault is { } failed)
            throw new InvalidOperationException("a thread of the spike failed", failed);
        return new Reading(
            [.. servers.Select(s => s.Read())],
            delivered,
            refusedDuring,
            dropped,
            took
        );
    }

    void Guard(Action run)
    {
        try
        {
            run();
        }
        catch (Exception failed)
        {
            fault ??= failed;
            stopping = true;
        }
    }

    void Loop(SendRing[] rings)
    {
        Native.PinTo(LoopCpu);
        var bytes = (int)(crowd.BytesPerSecond * TickEvery / Clock.Second);
        var next = Clock.Now;
        while (!stopping)
        {
            foreach (var ring in rings)
            {
                if (ring.Append(Pattern.At(ring.Tail, bytes)))
                    ring.Publish();
                else
                    refused++;
            }
            Volatile.Write(ref tickAt, Clock.Now);
            Volatile.Write(ref tick, tick + 1);
            next += TickEvery;
            var wait = next - Clock.Now;
            if (wait > 0)
                Thread.Sleep(TimeSpan.FromMicroseconds(wait));
        }
    }

    static Socket Open()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
        {
            Blocking = false,
            ReceiveBufferSize = 7_340_032,
            SendBufferSize = 7_340_032,
        };
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        return socket;
    }

    sealed class Peer(
        int index,
        SpikeEngine engine,
        Sealer sealer,
        Sealer opener,
        SocketAddress address
    )
    {
        public int Index => index;
        public SpikeEngine Engine => engine;
        public Sealer Sealer => sealer;
        public Sealer Opener => opener;
        public SocketAddress Address => address;
        public bool Heard { get; set; }
    }

    sealed class ServerWorker(WorkerSpike spike, int cpu) : IDisposable
    {
        const int UdpLevel = 17;
        const int UdpSegment = 103;
        const int MostInRun = 48;
        const int ReceiveBatch = 32;
        const int FlushBatch = 8;

        readonly Socket socket = Open();
        readonly List<Peer> peers = [];
        readonly Dictionary<ulong, Peer> byId = [];
        readonly Stack<Peer> heard = new();
        readonly byte[] run = new byte[MostInRun * SpikeEngine.Datagram];
        readonly byte[] incoming = new byte[2048];
        readonly List<long> drains = [];
        long parked;
        long datagrams;
        long sendCalls;
        long acks;
        long overruns;
        volatile WorkerReading? reading;

        public bool HasRead => reading is not null;
        public int Port =>
            (
                (IPEndPoint)(
                    socket.LocalEndPoint ?? throw new InvalidOperationException("not bound")
                )
            ).Port;
        public IEnumerable<SendRing> Rings => peers.Select(p => p.Engine.Ring);

        public WorkerReading Read() =>
            reading ?? throw new InvalidOperationException("the window never closed");

        public void Add(ulong id, ulong seed, IPEndPoint to)
        {
            var engine = new SpikeEngine(id, Candidate.Chosen.Create(), 1 << 17, 512, Clock.Now);
            var peer = new Peer(
                peers.Count,
                engine,
                new Sealer(seed),
                new Sealer(~seed),
                to.Serialize()
            );
            peers.Add(peer);
            byId.Add(id, peer);
        }

        public void Run()
        {
            Native.PinTo(cpu);
            if (spike.offload)
                socket.SetRawSocketOption(
                    UdpLevel,
                    UdpSegment,
                    BitConverter.GetBytes(SpikeEngine.Datagram)
                );
            var wheel = new Wheel(peers.Count, Clock.Now);
            var from = new SocketAddress(AddressFamily.InterNetwork);
            var (seen, seenAt, cursor, phase) = (0L, 0L, peers.Count, 0);
            var start = default((
                long Wall,
                long Parked,
                long Thread,
                long Datagrams,
                long Calls,
                long Acks,
                long Overruns,
                (long Busy, long Interrupts, long Total) Cpu
            ));
            while (!spike.stopping)
            {
                var now = Clock.Now;
                if (spike.phase != phase)
                {
                    phase = spike.phase;
                    var mark = (
                        now,
                        parked,
                        Native.ThreadTime(),
                        datagrams,
                        sendCalls,
                        acks,
                        overruns,
                        Native.CpuTicks(cpu)
                    );
                    if (phase == 1)
                    {
                        start = mark;
                        drains.Clear();
                    }
                    else
                    {
                        var wall = (double)(now - start.Wall);
                        reading = new WorkerReading(
                            1 - ((parked - start.Parked) / wall),
                            (mark.Item8.Busy - start.Cpu.Busy)
                                / (double)Math.Max(1, mark.Item8.Total - start.Cpu.Total),
                            (mark.Item3 - start.Thread) / wall,
                            datagrams - start.Datagrams,
                            sendCalls - start.Calls,
                            acks - start.Acks,
                            [.. drains],
                            overruns - start.Overruns
                        );
                    }
                }

                var worked = false;
                for (var i = 0; i < ReceiveBatch && socket.Available > 0; i++)
                {
                    var length = socket.ReceiveFrom(incoming, SocketFlags.None, from);
                    Take(incoming.AsSpan(0, length), from);
                    worked = true;
                }
                while (heard.TryPop(out var peer))
                {
                    peer.Heard = false;
                    Pump(peer, wheel);
                }

                if (Volatile.Read(ref spike.tick) is var ticks && ticks != seen)
                {
                    if (cursor < peers.Count)
                    {
                        overruns++;
                        drains.Add(now - seenAt);
                    }
                    seen = ticks;
                    seenAt = Volatile.Read(ref spike.tickAt);
                    cursor = 0;
                }
                if (cursor < peers.Count)
                {
                    for (var i = 0; i < FlushBatch && cursor < peers.Count; i++)
                    {
                        peers[cursor].Engine.Flush();
                        Pump(peers[cursor++], wheel);
                    }
                    if (cursor == peers.Count)
                        drains.Add(Clock.Now - seenAt);
                    worked = true;
                }

                while (wheel.Take(now) is >= 0 and var due)
                {
                    Pump(peers[due], wheel);
                    worked = true;
                }
                if (worked)
                    continue;
                now = Clock.Now;
                socket.Poll(1_000, SelectMode.SelectRead);
                parked += Clock.Now - now;
            }
        }

        void Take(Span<byte> packet, SocketAddress from)
        {
            acks++;
            if (
                !byId.TryGetValue(
                    System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(packet[1..]),
                    out var peer
                )
            )
                return;
            if (!peer.Opener.Open(packet))
                throw new InvalidDataException($"a packet from {from} did not open");
            peer.Engine.OnPacket(Clock.Now, packet[..^SpikeEngine.Tag]);
            if (peer.Heard)
                return;
            peer.Heard = true;
            heard.Push(peer);
        }

        void Pump(Peer peer, Wheel wheel)
        {
            var now = Clock.Now;
            var engine = peer.Engine;
            if (engine.Deadline(now) <= now)
                engine.OnDeadline(now);
            var filled = 0;
            while (
                engine.Write(now, run.AsSpan(filled, SpikeEngine.Datagram)) is > 0 and var length
            )
            {
                peer.Sealer.Seal(run.AsSpan(filled, length));
                filled += length;
                datagrams++;
                if (spike.offload && length == SpikeEngine.Datagram && filled < run.Length)
                    continue;
                Send(peer, ref filled);
            }
            if (filled > 0)
                Send(peer, ref filled);
            wheel.Schedule(peer.Index, engine.Deadline(now));
        }

        void Send(Peer peer, ref int filled)
        {
            socket.SendTo(run.AsSpan(0, filled), SocketFlags.None, peer.Address);
            sendCalls++;
            filled = 0;
        }

        public void Dispose()
        {
            socket.Dispose();
            foreach (var peer in peers)
            {
                peer.Sealer.Dispose();
                peer.Opener.Dispose();
            }
        }
    }

    // Never sleeps: on loopback the sending worker would pay to wake it.
    sealed class ClientWorker(WorkerSpike spike, int cpu) : IDisposable
    {
        const int Held = 1 << 14;
        const int Slot = 1280;

        readonly Socket socket = Open();
        readonly List<Peer> peers = [];
        readonly Dictionary<ulong, Peer> byId = [];
        readonly byte[] packets = new byte[Held * Slot];
        readonly (long Due, int Length)[] arrivals = new (long, int)[Held];
        readonly byte[] outgoing = new byte[SpikeEngine.Datagram];
        readonly Rng faults = new((ulong)cpu);
        long delivered;

        public int Port =>
            (
                (IPEndPoint)(
                    socket.LocalEndPoint ?? throw new InvalidOperationException("not bound")
                )
            ).Port;
        public long Delivered => Volatile.Read(ref delivered);

        public void Add(ulong id, ulong seed, IPEndPoint to)
        {
            var engine = new SpikeEngine(id, Candidate.Plain.Create(), 1 << 12, 256, Clock.Now);
            var peer = new Peer(
                peers.Count,
                engine,
                new Sealer(~seed),
                new Sealer(seed),
                to.Serialize()
            );
            peers.Add(peer);
            byId.Add(id, peer);
        }

        public void Run()
        {
            Native.PinTo(cpu);
            var wheel = new Wheel(peers.Count, Clock.Now);
            var (head, tail) = (0L, 0L);
            while (!spike.stopping)
            {
                var now = Clock.Now;
                for (var i = 0; i < 64 && tail - head < Held && socket.Available > 0; i++)
                {
                    var at = (int)(tail % Held);
                    var length = socket.Receive(
                        packets.AsSpan(at * Slot, Slot),
                        SocketFlags.None,
                        out _
                    );
                    if (faults.Chance(spike.crowd.Loss))
                        continue;
                    arrivals[at] = (now + spike.crowd.RoundTrip, length);
                    tail++;
                }
                for (; head < tail && arrivals[head % Held].Due <= now; head++)
                {
                    var at = (int)(head % Held);
                    var packet = packets.AsSpan(at * Slot, arrivals[at].Length);
                    var peer = byId[
                        System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(packet[1..])
                    ];
                    if (!peer.Opener.Open(packet))
                        throw new InvalidDataException("a packet did not open");
                    var before = peer.Engine.Received;
                    peer.Engine.OnPacket(now, packet[..^SpikeEngine.Tag]);
                    Volatile.Write(ref delivered, delivered + peer.Engine.Received - before);
                    Pump(peer, wheel, now);
                }
                while (wheel.Take(now) is >= 0 and var due)
                    Pump(peers[due], wheel, now);
            }
        }

        void Pump(Peer peer, Wheel wheel, long now)
        {
            if (peer.Engine.Deadline(now) <= now)
                peer.Engine.OnDeadline(now);
            while (peer.Engine.Write(now, outgoing) is > 0 and var length)
            {
                peer.Sealer.Seal(outgoing.AsSpan(0, length));
                if (!faults.Chance(spike.crowd.Loss))
                    socket.SendTo(outgoing.AsSpan(0, length), SocketFlags.None, peer.Address);
            }
            wheel.Schedule(peer.Index, peer.Engine.Deadline(now));
        }

        public void Dispose()
        {
            socket.Dispose();
            foreach (var peer in peers)
            {
                peer.Sealer.Dispose();
                peer.Opener.Dispose();
            }
        }
    }
}
