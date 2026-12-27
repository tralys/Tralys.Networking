using System.Threading.Tasks.Sources;
using Tralys.Networking.Links;

namespace Tralys.Networking.Testing;

// One end of a link that delivers in order. What waits on it goes on right here, on the thread that moves the network.
sealed class SimStream(SimNetwork network, SimDevice device, SimLine line, int attachment)
    : ILinkTransport,
        IValueTaskSource<int>
{
    readonly int mapping = device.Mapping;
    readonly Queue<byte[]> arrived = new();
    readonly Queue<Passing> underWay = new();
    ManualResetValueTaskSourceCore<int> reading;
    TaskCompletionSource? writing;
    Memory<byte> wanted;
    int taken;
    bool isReading;
    bool hasEnded;
    bool isClosed;
    bool isMoving;
    long lastArrival;
    long triesAgainAfter;

    // Without a moment to arrive at for as long as it waits for its turn.
    sealed class Passing(int bytes, Action<SimStream> arrive)
    {
        public int Bytes => bytes;
        public Action<SimStream> Arrive => arrive;
        public long? At { get; set; }
    }

    public SimStream? Peer { get; set; }

    public ValueTask<int> ReadAsync(Memory<byte> target, bool isAside)
    {
        using var use = network.Use();
        if (isClosed)
            throw new IOException("the link is closed");
        wanted = target;
        if (TryTake(out var length))
            return new ValueTask<int>(length);
        reading.Reset();
        isReading = true;
        return new ValueTask<int>(this, reading.Version);
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes)
    {
        using var use = network.Use();
        if (isClosed)
            throw new IOException("the link is closed");
        var segment = device.Path.BytesPerSecond is null ? bytes.Length : SimNetwork.FullSegment;
        for (; bytes.Length > segment; bytes = bytes[segment..])
            Send(bytes[..segment]);
        Send(bytes);
        if (line.HasRoom(0))
            return default;
        var room = writing = new TaskCompletionSource();
        line.AwaitRoom(() => room.TrySetResult());
        return new ValueTask(room.Task);
    }

    void Send(ReadOnlyMemory<byte> bytes)
    {
        var sent = bytes.ToArray();
        Pass(sent.Length, peer => peer.Arrive(sent));
    }

    public ValueTask EndWritingAsync()
    {
        Pass(0, peer => peer.End());
        return default;
    }

    void Pass(int bytes, Action<SimStream> arrive)
    {
        var passing = new Passing(bytes, arrive);
        underWay.Enqueue(passing);
        line.Enter(bytes, through => LeaveLine(passing, through));
    }

    void LeaveLine(Passing passing, long through)
    {
        var arrives =
            through
            + SimNetwork.DelayOn(device)
            + SimNetwork.ResentOn(device, passing.Bytes, SimNetwork.FirstWait(device));
        passing.At = lastArrival = Math.Max(lastArrival, arrives);
        if (isMoving)
            return;
        isMoving = true;
        network.At(lastArrival, DeliverDue);
    }

    // What a path that is down does not carry is sent again, as TCP would, after twice as long each time. A device with another address, or behind a router that forgot it, never hears of it.
    void DeliverDue()
    {
        if (attachment != device.Attachment || mapping != device.Mapping || Peer is not { } peer)
            return;
        if (!device.Path.IsUp)
        {
            triesAgainAfter = Math.Min(
                Math.Max(SimNetwork.FirstWait(device), 2 * triesAgainAfter),
                SimNetwork.LongestWait
            );
            network.At(network.Now + triesAgainAfter, DeliverDue);
            return;
        }
        triesAgainAfter = 0;
        while (underWay.TryPeek(out var next) && next.At is { } at)
        {
            if (at > network.Now)
            {
                network.At(at, DeliverDue);
                return;
            }
            underWay.Dequeue();
            next.Arrive(peer);
        }
        isMoving = false;
    }

    // Nobody sends again for a link that is gone: of what is under way only a first window arrives.
    void DropUnsent()
    {
        var left = SimNetwork.FirstWindow;
        for (var count = underWay.Count; count > 0; count--)
        {
            var next = underWay.Dequeue();
            left -= next.Bytes;
            if (left >= 0)
                underWay.Enqueue(next);
        }
    }

    void Arrive(byte[] bytes)
    {
        if (isClosed)
            return;
        arrived.Enqueue(bytes);
        Wake();
    }

    void End()
    {
        hasEnded = true;
        Wake();
    }

    void Wake()
    {
        if (!isReading || !TryTake(out var length))
            return;
        isReading = false;
        reading.SetResult(length);
    }

    bool TryTake(out int length)
    {
        length = 0;
        if (!arrived.TryPeek(out var first))
            return hasEnded;
        length = Math.Min(wanted.Length, first.Length - taken);
        first.AsMemory(taken, length).CopyTo(wanted);
        taken += length;
        if (taken == first.Length)
        {
            arrived.Dequeue();
            taken = 0;
        }
        return true;
    }

    public void Dispose()
    {
        if (isClosed)
            return;
        isClosed = true;
        DropUnsent();
        Pass(0, peer => peer.End());
        writing?.TrySetException(new IOException("the link is closed"));
        if (isReading)
        {
            isReading = false;
            reading.SetException(new IOException("the link is closed"));
        }
    }

    int IValueTaskSource<int>.GetResult(short token) => reading.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => reading.GetStatus(token);

    void IValueTaskSource<int>.OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags
    ) => reading.OnCompleted(continuation, state, token, flags);
}
