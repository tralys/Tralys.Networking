using Tralys.Networking.Boundary;
using Tralys.Networking.Engine;
using Tralys.Networking.Records;
using Tralys.Networking.Tests.Boundary;

namespace Tralys.Networking.Tests.Records;

// One end of a TLS session: its loop, its engine, and the bytes it has given the link.
sealed class RecordEnd
{
    public static readonly NetLimits Limits = new(262_144, 65_536, 2_097_152);

    readonly LoopSide<Hardware> loop;
    readonly PoisoningPool<Hardware> sendPool = new();
    readonly PoisoningPool<Hardware> receivePool = new();

    public RecordEnd(
        bool isServer,
        NetLimits? limits = null,
        int slots = 64,
        long silenceLimit = 15 * Micros.Second
    )
    {
        loop = new LoopSide<Hardware>(1, slots, 1 << 18, sendPool);
        Link = new Link<Hardware>(0, loop.Lanes[0], Limits.Queue);
        Core = new RecordCore(
            new SessionSetup
            {
                IsServer = isServer,
                Link = new WorkerLink<Hardware>(Link),
                Limits = limits ?? Limits,
                AdmittedLimits = limits ?? Limits,
                Pool = receivePool,
                SilenceLimit = silenceLimit,
            }
        );
    }

    public Link<Hardware> Link { get; }
    public RecordCore Core { get; }
    public List<(ReceivedKind Kind, long At)> Events { get; } = [];
    public Queue<byte[]> Received { get; } = new();
    public List<long> ArrivedAt { get; } = [];
    public CloseWord DownWhy { get; private set; }
    public long Unproven => Link.Appended - Hardware.Read(ref Link.FromWorker.Released);

    public bool Has(ReceivedKind kind) => Events.Exists(one => one.Kind == kind);

    public bool Append(ReadOnlySpan<byte> message)
    {
        var isAccepted = loop.AppendMessage(Link, message);
        loop.Flush();
        return isAccepted;
    }

    public void Close(CloseWord word) => loop.Close(Link, word);

    public void Receive(long now)
    {
        for (var looks = 0; looks < 2; looks++)
        {
            while (loop.TryReceive(out var arrival))
            {
                if (arrival.Kind == ReceivedKind.Message)
                {
                    var message = new byte[arrival.Length];
                    arrival.Read(message);
                    Received.Enqueue(message);
                    ArrivedAt.Add(arrival.ArrivedAt);
                    continue;
                }
                Events.Add((arrival.Kind, now));
                if (arrival.Kind == ReceivedKind.Down)
                    DownWhy = arrival.Why;
            }
            Core.Deliver(now);
        }
    }

    public byte[]? Write(long now)
    {
        var target = new byte[RecordCore.LargestWrite];
        var length = Core.Write(target, now);
        return length == 0 ? null : target[..length];
    }

    public (int Receiving, int Sending) BlocksLeft()
    {
        Core.Dispose();
        loop.Reclaim(Link);
        return (receivePool.Rented, sendPool.Rented);
    }
}
