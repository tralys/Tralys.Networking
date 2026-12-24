using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Tralys.Networking.Spikes.Engine;

namespace Tralys.Networking.Spikes.SpeedControl;

sealed class RelayedNetwork : INetwork, IDisposable
{
    const int PollMicroseconds = 1_000;

    sealed class Joined(int index, Lane lane, Path path, ILink? link, ulong seed)
    {
        public int Index => index;
        public Lane Lane => lane;
        public Path Path => path;
        public ILink? Link => link;
        public Rng Faults { get; } = new(seed);
        public long[] LastArrival { get; } = new long[2];
        public Sealer[] Sealers { get; } = [new(seed), new(~seed)];
        public Sealer[] Openers { get; } = [new(~seed), new(seed)];
    }

    readonly List<Joined> lanes = [];
    readonly Dictionary<ulong, Joined> byId = [];
    readonly PriorityQueue<Action, long>[] calls = [new(), new(), new()];
    readonly Socket[] ends = [Open(), Open()];
    readonly Socket[] relays = [Open(), Open()];
    long origin;
    Exception? fault;

    public long Now => Clock.Now - origin;

    public long WorstPause { get; private set; }

    public void Add(Lane lane, Path path, ILink? link, ulong seed)
    {
        var joined = new Joined(lanes.Count, lane, path, link, seed);
        lanes.Add(joined);
        if (!byId.TryAdd(lane.Id, joined))
            throw new ArgumentException("two lanes with one id", nameof(lane));
    }

    public void At(long when, Seat seat, Action call) => calls[(int)seat].Enqueue(call, when);

    public void Run(long until)
    {
        origin = Clock.Now;
        Thread[] threads =
        [
            new(() => Guard(() => RunEnd(0, until))),
            new(() => Guard(() => RunEnd(1, until))),
            new(() => Guard(() => RunRelay(until))),
        ];
        foreach (var thread in threads)
            thread.Start();
        foreach (var thread in threads)
            thread.Join();
        if (fault is { } failed)
            throw new InvalidOperationException("a relay thread failed", failed);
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
        }
    }

    void RunEnd(int side, long until)
    {
        var socket = ends[side];
        var relay =
            relays[side].LocalEndPoint?.Serialize()
            ?? throw new InvalidOperationException("not bound");
        var flushAt = lanes.Select(l => l.Lane.FirstFlush).ToArray();
        var packet = new byte[2048];
        var last = Now;
        while (Now is var now && now < until && fault is null)
        {
            Paused(ref last, now);
            Call((Seat)side, now);
            while (Receive(socket, packet, out var length))
            {
                now = Now;
                var joined = byId[BinaryPrimitives.ReadUInt64BigEndian(packet.AsSpan(1))];
                if (!joined.Openers[side].Open(packet.AsSpan(0, length)))
                    throw new InvalidDataException("a packet did not open");
                joined.Lane[side].OnPacket(now, packet.AsSpan(0, length - SpikeEngine.Tag));
                if (side == 1)
                    joined.Lane.Arrived(now);
                Pump(joined, side, socket, relay, packet, now);
            }
            foreach (var joined in lanes)
            {
                now = Now;
                if (flushAt[joined.Index] <= now)
                {
                    flushAt[joined.Index] += Lane.FlushEvery;
                    if (side == 0)
                        joined.Lane.AppendServer(now);
                    else
                        joined.Lane.AppendClient();
                    Pump(joined, side, socket, relay, packet, now);
                }
                else if (joined.Lane[side].Deadline(now) <= now)
                {
                    Pump(joined, side, socket, relay, packet, now);
                }
            }
            socket.Poll(PollMicroseconds, SelectMode.SelectRead);
        }
    }

    static void Pump(
        Joined joined,
        int side,
        Socket socket,
        SocketAddress to,
        byte[] packet,
        long now
    )
    {
        var engine = joined.Lane[side];
        if (engine.Deadline(now) <= now)
            engine.OnDeadline(now);
        while (engine.Write(now, packet) is > 0 and var length)
        {
            joined.Sealers[side].Seal(packet.AsSpan(0, length));
            socket.SendTo(packet.AsSpan(0, length), SocketFlags.None, to);
        }
    }

    void RunRelay(long until)
    {
        SocketAddress[] targets =
        [
            ends[0].LocalEndPoint?.Serialize() ?? throw new InvalidOperationException("not bound"),
            ends[1].LocalEndPoint?.Serialize() ?? throw new InvalidOperationException("not bound"),
        ];
        var held = new PriorityQueue<(byte[] Packet, int Length, int To), (long, long)>();
        var free = new Stack<byte[]>();
        var serial = 0L;
        var last = Now;
        while (Now is var now && now < until && fault is null)
        {
            Paused(ref last, now);
            Call(Seat.Link, now);
            for (var side = 0; side < 2; side++)
            {
                while (true)
                {
                    var packet = free.TryPop(out var used) ? used : new byte[SpikeEngine.Datagram];
                    if (!Receive(relays[side], packet, out var length))
                    {
                        free.Push(packet);
                        break;
                    }
                    if (
                        Arrival(
                            byId[BinaryPrimitives.ReadUInt64BigEndian(packet.AsSpan(1))],
                            side,
                            length
                        ) is
                        { } at
                    )
                        held.Enqueue((packet, length, 1 - side), (at, serial++));
                    else
                        free.Push(packet);
                }
            }
            now = Now;
            while (held.TryPeek(out var next, out var due) && due.Item1 <= now)
            {
                held.Dequeue();
                relays[next.To]
                    .SendTo(next.Packet.AsSpan(0, next.Length), SocketFlags.None, targets[next.To]);
                free.Push(next.Packet);
            }
            if (!relays[1].Poll(0, SelectMode.SelectRead))
                relays[0].Poll(PollMicroseconds, SelectMode.SelectRead);
        }
    }

    long? Arrival(Joined joined, int side, int length)
    {
        if (joined.Faults.Chance(joined.Path.Loss))
            return null;
        var now = Now;
        var leaves = side == 0 && joined.Link is { } link ? link.Pass(length, now) : now;
        if (leaves is not { } at)
            return null;
        at += joined.Path.OneWay + joined.Faults.Below(joined.Path.Jitter + 1);
        return joined.LastArrival[side] = Math.Max(at, joined.LastArrival[side]);
    }

    void Call(Seat seat, long now)
    {
        var due = calls[(int)seat];
        while (due.TryPeek(out _, out var when) && when <= now)
            due.Dequeue()();
    }

    void Paused(ref long last, long now)
    {
        WorstPause = Math.Max(WorstPause, now - last);
        last = now;
    }

    static bool Receive(Socket socket, byte[] packet, out int length)
    {
        length = socket.Receive(packet, SocketFlags.None, out var error);
        return error switch
        {
            SocketError.Success => true,
            SocketError.WouldBlock => false,
            _ => throw new SocketException((int)error),
        };
    }

    static Socket Open()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
        {
            Blocking = false,
            ReceiveBufferSize = 7 << 20,
            SendBufferSize = 7 << 20,
        };
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    public void Dispose()
    {
        foreach (var socket in ends.Concat(relays))
            socket.Dispose();
        foreach (var sealer in lanes.SelectMany(l => l.Sealers.Concat(l.Openers)))
            sealer.Dispose();
    }
}
