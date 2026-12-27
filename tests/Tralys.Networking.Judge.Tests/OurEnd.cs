using Tralys.Networking.Paths;
using Tralys.Networking.Speed;
using Tralys.Networking.Tests.Engine;

namespace Tralys.Networking.Judge.Tests;

interface IPeer : IDisposable
{
    int MessagesRead { get; }

    // A client can only be heard at a new address under an id it has not used yet.
    bool CanMove { get; }

    void AppendNext();

    void Move(int path, long now);

    long Deadline(long now);

    void OnDeadline(long now);

    int Write(Span<byte> packet, long now, out int path);

    void Read(ReadOnlySpan<byte> packet, int path, long now);
}

sealed class OurEnd : IPeer, IClientSockets
{
    readonly End end;
    readonly Queue<byte[]> outgoing;
    readonly byte[][] incoming;
    readonly bool isServer;
    int opened = 1;

    public OurEnd(
        bool isServer,
        byte[][] outgoing,
        byte[][] incoming,
        NetLimits limits,
        ulong seed,
        bool holdsOneId
    )
    {
        this.isServer = isServer;
        this.outgoing = new Queue<byte[]>(outgoing);
        this.incoming = incoming;
        end = new End(
            new EndSetup(isServer)
            {
                Limits = limits,
                PeerWindow = limits.Window,
                Speed = new Cubic(),
                Seed = seed,
                First = RouteOf(0),
                Sockets = this,
                FirstIds = holdsOneId ? End.FirstIds[..1] : End.FirstIds,
            }
        );
    }

    public int MessagesRead { get; private set; }

    public bool CanMove => end.SpareIds > 0;

    Route RouteOf(int path) =>
        isServer
            ? new Route(new NetAddress((UInt128)(path + 1), (ushort)(path + 1)), 0)
            : new Route(default, path);

    public bool TryOpen(bool isV6, out int socket)
    {
        socket = opened++;
        return true;
    }

    public void Close(int socket) { }

    public void AppendNext()
    {
        if (!end.Append(outgoing.Dequeue()))
            throw new InvalidOperationException("an append was refused");
    }

    public void Move(int path, long now)
    {
        opened = path;
        end.Core.OnNetworkChanged(now);
    }

    public long Deadline(long now) => end.Core.Deadline(now);

    public void OnDeadline(long now)
    {
        end.Core.OnDeadline(now);
        Check();
    }

    public int Write(Span<byte> packet, long now, out int path)
    {
        var size = end.Core.Write(packet, now, out var route);
        path = isServer ? route.Remote.Port - 1 : route.Socket;
        return size;
    }

    public void Read(ReadOnlySpan<byte> packet, int path, long now)
    {
        end.Core.OnPacket(packet.ToArray(), RouteOf(path), now);
        Check();
        end.Receive(now);
        while (end.Received.TryDequeue(out var message))
            if (!message.AsSpan().SequenceEqual(incoming[MessagesRead++]))
                throw new InvalidOperationException("a message was changed or out of order");
    }

    void Check()
    {
        if (end.Core.ClosedWith is { } code)
            throw new InvalidOperationException($"we closed with {code}");
        if (end.Core.IsOver)
            throw new InvalidOperationException("our end is over");
    }

    public void Dispose() => end.Core.Dispose();
}
