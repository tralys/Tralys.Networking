using Tralys.Networking.Boundary;
using Tralys.Networking.Tests.Records;

namespace Tralys.Networking.Judge.Tests;

interface IRecordPeer : IDisposable
{
    const int Reason = 7;

    int MessagesRead { get; }

    bool HasHeardClose { get; }

    void AppendNext();

    // Everything appended goes first.
    void Close();

    long Deadline(long now);

    void OnDeadline(long now);

    void OnWritten();

    byte[]? Write(long now);

    void Read(ReadOnlySpan<byte> bytes, long now);
}

sealed class OurRecordEnd(bool isServer, byte[][] outgoing, byte[][] incoming, NetLimits limits)
    : IRecordPeer
{
    readonly RecordEnd end = new(isServer, limits);
    readonly Queue<byte[]> outgoing = new(outgoing);

    public int MessagesRead { get; private set; }
    public bool HasHeardClose { get; private set; }

    public void AppendNext()
    {
        if (!end.Append(outgoing.Dequeue()))
            throw new InvalidOperationException("an append was refused");
    }

    public void Close() => end.Close(CloseWord.Drain(IRecordPeer.Reason));

    public long Deadline(long now) => end.Core.Deadline(now);

    public void OnDeadline(long now)
    {
        end.Core.OnDeadline(now);
        Check(now);
    }

    public void OnWritten() => end.Core.OnWritten();

    public byte[]? Write(long now) => end.Write(now);

    public void Read(ReadOnlySpan<byte> bytes, long now)
    {
        end.Core.OnBytes(bytes, now);
        Check(now);
    }

    void Check(long now)
    {
        end.Receive(now);
        while (end.Received.TryDequeue(out var message))
            if (!message.AsSpan().SequenceEqual(incoming[MessagesRead++]))
                throw new InvalidOperationException("a message was changed or out of order");
        if (!end.Has(ReceivedKind.Down))
            return;
        HasHeardClose = end.DownWhy.Cause == DownCause.PeerReason;
        if (end.DownWhy.Reason != IRecordPeer.Reason)
            throw new InvalidOperationException(
                $"our end is over: {end.DownWhy.Cause}, {end.DownWhy.Reason:x}"
            );
    }

    public void Dispose() => end.Core.Dispose();
}
