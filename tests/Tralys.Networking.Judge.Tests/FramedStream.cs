using System.Runtime.InteropServices;

namespace Tralys.Networking.Judge.Tests;

// The judges know a stream of bytes, so the messages of both ways are framed for them, and what arrives is held against what was meant.
sealed unsafe class FramedStream : IDisposable
{
    readonly byte[] expected;
    readonly Queue<long> sendEnds;
    readonly Queue<long> readEnds;
    long received;

    public FramedStream(byte[][] outgoing, byte[][] incoming)
    {
        (expected, readEnds) = Frame(incoming);
        (var toSend, sendEnds) = Frame(outgoing);
        Outgoing = (byte*)NativeMemory.Alloc((nuint)toSend.Length + 1);
        toSend.CopyTo(new Span<byte>(Outgoing, toSend.Length));
    }

    public byte* Outgoing { get; }
    public long Offered { get; private set; }
    public int MessagesRead { get; private set; }

    public void OfferNext() => Offered = sendEnds.Dequeue();

    public bool TryTake(long offset, ReadOnlySpan<byte> bytes)
    {
        if (
            offset != received
            || received + bytes.Length > expected.Length
            || !bytes.SequenceEqual(expected.AsSpan((int)offset, bytes.Length))
        )
            return false;
        received += bytes.Length;
        while (readEnds.TryPeek(out var last) && last <= received)
        {
            readEnds.Dequeue();
            MessagesRead++;
        }
        return true;
    }

    static (byte[] Stream, Queue<long> Ends) Frame(byte[][] messages)
    {
        var framed = new List<byte>();
        var ends = new Queue<long>();
        var length = new byte[8];
        foreach (var message in messages)
        {
            framed.AddRange(length.AsSpan(0, Varint.Write(length, message.Length)));
            framed.AddRange(message);
            ends.Enqueue(framed.Count);
        }
        return ([.. framed], ends);
    }

    public void Dispose() => NativeMemory.Free(Outgoing);
}
