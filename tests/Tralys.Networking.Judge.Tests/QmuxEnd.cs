using System.Runtime.InteropServices;
using Tralys.Networking.Records;

namespace Tralys.Networking.Judge.Tests;

// A real dwnx connection.
sealed unsafe class QmuxEnd : IRecordPeer
{
    readonly GCHandle self;
    readonly FramedStream stream;
    readonly nint qmux;
    bool isClosing;
    bool isClosed;

    public QmuxEnd(bool isServer, byte[][] outgoing, byte[][] incoming, int window)
    {
        self = GCHandle.Alloc(this);
        stream = new FramedStream(outgoing, incoming);
        qmux = NativeQmux.New(
            isServer ? 1 : 0,
            (ulong)window,
            &OnReceived,
            GCHandle.ToIntPtr(self)
        );
        if (qmux == 0)
            throw new InvalidOperationException("dwnx refused the setup");
    }

    public int MessagesRead => stream.MessagesRead;
    public bool HasHeardClose { get; private set; }

    public void AppendNext()
    {
        stream.OfferNext();
        NativeQmux.Offer(qmux, stream.Outgoing, (ulong)stream.Offered);
    }

    public void Close() => isClosing = true;

    public long Deadline(long now) => Micros.Never;

    public void OnDeadline(long now) { }

    public void OnWritten() { }

    public byte[]? Write(long now)
    {
        var record = new byte[RecordCore.LargestWrite];
        fixed (byte* target = record)
        {
            var size = NativeQmux.Write(qmux, target, Nanoseconds(now));
            if (size == 0 && isClosing)
            {
                size = NativeQmux.Close(qmux, target, IRecordPeer.Reason, Nanoseconds(now));
                isClosed = size > 0;
                isClosing = !isClosed;
            }
            if (size < 0)
                throw Failed((int)size);
            return size == 0 ? null : record[..(int)size];
        }
    }

    public void Read(ReadOnlySpan<byte> bytes, long now)
    {
        if (isClosed)
            return;
        var error = TryRead(bytes, now);
        HasHeardClose |= NativeQmux.IsDraining(error) != 0;
        if (error < 0 && !HasHeardClose)
            throw Failed(error);
    }

    // How it would end the connection, or null when it has no complaint.
    public string? EndingFor(ReadOnlySpan<byte> bytes, long now) =>
        TryRead(bytes, now) switch
        {
            >= 0 => null,
            var error when NativeQmux.IsDraining(error) != 0 => "was closed",
            var error => $"closes {NativeQmux.CloseCode(error):x}",
        };

    int TryRead(ReadOnlySpan<byte> bytes, long now)
    {
        fixed (byte* source = bytes)
            return NativeQmux.Read(qmux, source, (ulong)bytes.Length, Nanoseconds(now));
    }

    static ulong Nanoseconds(long now) => (ulong)now * 1_000;

    static InvalidOperationException Failed(int code) =>
        new($"dwnx: {Marshal.PtrToStringUTF8(NativeQmux.Error(code))}");

    [UnmanagedCallersOnly]
    static int OnReceived(nint user, ulong offset, byte* data, nuint length) =>
        GCHandle.FromIntPtr(user).Target is QmuxEnd end
        && end.stream.TryTake((long)offset, new ReadOnlySpan<byte>(data, (int)length))
            ? 0
            : 1;

    public void Dispose()
    {
        NativeQmux.Free(qmux);
        stream.Dispose();
        self.Free();
    }
}
