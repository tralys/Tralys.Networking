using Tralys.Networking.Boundary;
using Tralys.Networking.Engine;
using Tralys.Networking.Packets;
using Tralys.Networking.Paths;
using Tralys.Networking.Speed;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Boundary;

namespace Tralys.Networking.Tests.Engine;

class FixedWindow(long window, long bytesPerSecond = 1 << 30) : SpeedControl
{
    public override long Window => window;
    public override long BytesPerSecond => bytesPerSecond;
    protected override long Burst => 10 * ShortPacket.Datagram;

    public override void OnAcknowledged(
        ReadOnlySpan<SettledPacket> packets,
        RoundTrip roundTrip,
        bool isSampled,
        long now
    ) { }

    public override void OnLost(
        ReadOnlySpan<SettledPacket> packets,
        bool isPersistent,
        long now
    ) { }
}

sealed class RecordingWindow(long window, long bytesPerSecond = 1 << 30)
    : FixedWindow(window, bytesPerSecond)
{
    public List<bool> Losses { get; } = [];
    public int TimesHeldBack { get; private set; }

    public override void OnHeldBack(long now) => TimesHeldBack++;

    public override void OnLost(ReadOnlySpan<SettledPacket> packets, bool isPersistent, long now) =>
        Losses.Add(isPersistent);
}

sealed record EndSetup(bool IsServer)
{
    public NetLimits Limits { get; init; } = new(262_144, 65_536, 2_097_152);
    public NetLimits? Admitted { get; init; }
    public long PeerWindow { get; init; } = 262_144;
    public SpeedControl Speed { get; init; } = new FixedWindow(64 * ShortPacket.Datagram);
    public ulong Seed { get; init; } = 1;
    public long FirstNumber { get; init; }
    public int Slots { get; init; } = 64;

    // Null for a server that nobody has reached yet.
    public Route? First { get; init; } = new Route(default, 0);
    public IClientSockets Sockets { get; init; } = new CountedSockets(opens: false);
    public ulong[] FirstIds { get; init; } = End.FirstIds;
    public bool Dials { get; init; }
    public long Failures { get; init; }
    public long SilenceLimit { get; init; } = 15 * Micros.Second;
}

sealed class CountedSockets(bool opens = true) : IClientSockets
{
    public List<int> Open { get; } = [0];

    public int Opened { get; private set; }

    // Those that did not have to be closed at once for want of an id.
    public int Kept { get; private set; }

    public bool TryOpen(bool isV6, out int socket)
    {
        socket = -1;
        if (!opens)
            return false;
        socket = ++Opened;
        Kept++;
        Open.Add(socket);
        return true;
    }

    public void Close(int socket)
    {
        Kept -= socket == Opened ? 1 : 0;
        Open.Remove(socket);
    }
}

sealed class CountingIds : IIdRegistry
{
    ulong next = 1_000;

    public HashSet<ulong> Removed { get; } = [];

    public PathId Issue(long sequence) => End.Named(sequence, next++);

    public void Remove(ulong id) => Removed.Add(id);
}

// One endpoint's engine with the loop's side of its connection, all on one thread.
sealed class End
{
    readonly LoopSide<Hardware> loop;
    readonly PoisoningPool<Hardware> sendPool = new();
    readonly PoisoningPool<Hardware> receivePool = new();
    readonly PathRules paths;
    readonly HeldIds held;

    public End(EndSetup setup)
    {
        IsServer = setup.IsServer;
        loop = new LoopSide<Hardware>(1, setup.Slots, 1 << 18, sendPool);
        Link = new Link<Hardware>(0, loop.Lanes[0], setup.Limits.Queue);
        Link.IsUp = true;
        loop.Open(Link);
        var entropy = new EntropySource(new SimRandom(setup.Seed).Fill);
        var silence = new SilenceMeter(
            0,
            NetTiming.GivesUpAfter(setup.IsServer, setup.SilenceLimit)
        );
        held = new HeldIds(Numbered(setup.FirstIds));
        paths = setup.IsServer
            ? new ServerPaths(setup.First, new IssuedIds(Numbered(FirstIds), Ids), entropy)
            : new ClientPaths(
                setup.Sockets,
                held,
                silence,
                setup.First?.Socket ?? 0,
                false,
                entropy,
                setup.Dials ? 0 : null
            );
        Core = new QuicCore(
            new CoreSetup
            {
                IsServer = setup.IsServer,
                Sealer = new PacketSecret(SecretOf(setup.IsServer)).Seal(setup.FirstNumber),
                Opener = new PacketSecret(SecretOf(!setup.IsServer)).Open(
                    setup.IsServer,
                    setup.Failures
                ),
                Paths = paths,
                Silence = silence,
                SilenceLimit = setup.SilenceLimit,
                Link = new WorkerLink<Hardware>(Link),
                Limits = setup.Limits,
                AdmittedLimits = setup.Admitted ?? setup.Limits,
                PeerWindow = setup.PeerWindow,
                Pool = receivePool,
                Speed = setup.Speed,
                Entropy = entropy,
                FirstNumber = setup.FirstNumber,
                Dials = setup.Dials,
            }
        );
    }

    public static ulong[] FirstIds { get; } =
    [.. Enumerable.Range(1, HeldIds.Limit).Select(i => 0x0101_0101_0101_0100UL + (ulong)i)];

    public static PathId Named(long sequence, ulong id) => new(sequence, id, new UInt128(id, ~id));

    public static PathId[] Numbered(params ulong[] ids) =>
        [.. ids.Select((id, sequence) => Named(sequence, id))];

    public bool IsServer { get; }
    public CountingIds Ids { get; } = new();
    public int SpareIds => held.Spare;
    public ulong? ActiveId => paths.IdFor(paths.Active);

    public ulong? IdOn(Route route) => paths.IdFor(route);

    public List<ReceivedKind> Events { get; } = [];
    public CloseWord DownWhy { get; private set; }
    public Link<Hardware> Link { get; }
    public QuicCore Core { get; }
    public Queue<byte[]> Received { get; } = new();
    public long Unconfirmed => Link.Appended - Hardware.Read(ref Link.FromWorker.Released);

    public static byte[] SecretOf(bool isServer) =>
        [.. Enumerable.Repeat((byte)(isServer ? 0x51 : 0xC1), PacketSecret.Size)];

    public void Close(CloseWord word) => loop.Close(Link, word);

    public bool Append(ReadOnlySpan<byte> message)
    {
        var isAccepted = loop.AppendMessage(Link, message);
        loop.Flush();
        return isAccepted;
    }

    public void Admit() => Link.Admit(Link.Cap);

    public void Receive(long now)
    {
        while (TryReceive(now, out var arrival))
        {
            var message = new byte[arrival.Length];
            arrival.Read(message);
            Received.Enqueue(message);
        }
    }

    public int Discarded { get; private set; }

    public void Discard(long now)
    {
        while (TryReceive(now, out _))
            Discarded++;
    }

    // A slot is free only once the next receive has begun, so a full ring takes one more look.
    bool TryReceive(long now, out Arrival<Hardware> arrival)
    {
        for (var looks = 0; looks < 2; looks++)
        {
            while (loop.TryReceive(out arrival))
            {
                if (arrival.Kind == ReceivedKind.Message)
                    return true;
                Events.Add(arrival.Kind);
                if (arrival.Kind == ReceivedKind.Down)
                    DownWhy = arrival.Why;
            }
            Core.Deliver(now);
        }
        arrival = default;
        return false;
    }

    public byte[]? Write(long now) => Write(now, out _);

    public byte[]? Write(long now, out Route route)
    {
        var packet = new byte[ShortPacket.Datagram];
        var size = Core.Write(packet, now, out route);
        return size == 0 ? null : packet[..size];
    }

    public (int Receiving, int Sending) BlocksLeft()
    {
        Core.Dispose();
        loop.Reclaim(Link);
        return (receivePool.Rented, sendPool.Rented);
    }
}
