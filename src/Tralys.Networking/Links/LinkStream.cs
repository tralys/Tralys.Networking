using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Tralys.Networking.Links;

internal interface ILinkTransport : IDisposable
{
    // 0 once the peer has ended its side. Aside, nothing is unpacked on the thread that asks, where the transport has any to spare.
    ValueTask<int> ReadAsync(Memory<byte> target, bool isAside);

    ValueTask WriteAsync(ReadOnlyMemory<byte> bytes);

    // Tells the peer that nothing more will come, and leaves the reading side open.
    ValueTask EndWritingAsync();
}

internal enum LinkRead
{
    Nothing,
    Bytes,
    Ended,
}

// A link its worker never waits for. A read or write that finishes later calls `ready`, on any thread.
// Each system's TLS throws what it likes, so whatever a transport throws means that the link is gone.
[SuppressMessage(
    "Reliability",
    "CA2012",
    Justification = "Each awaiter is kept in its field, and its result taken once."
)]
internal sealed class LinkStream : IDisposable
{
    const int ReadBytes = 16_384;

    const int Idle = 0;
    const int Waiting = 1;
    const int Done = 2;

    readonly ILinkTransport transport;
    readonly Action ready;
    readonly Action onRead;
    readonly Action onWritten;

    // In one place for good, so that wiping it leaves no copy behind.
    readonly byte[] incoming = GC.AllocateUninitializedArray<byte>(ReadBytes, pinned: true);
    ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter read;
    ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter write;
    int reading;
    int writing;
    bool hasEnded;
    int isLetGo;

    public LinkStream(ILinkTransport transport, Action ready)
    {
        this.transport = transport;
        this.ready = ready;
        onRead = OnRead;
        onWritten = OnWritten;
    }

    public bool HasFailedToWrite { get; private set; }

    // What ended the reading, unless the peer did so in good order.
    public Exception? Failure { get; private set; }
    public bool IsWriting => Volatile.Read(ref writing) != Idle;

    // The bytes stay valid until the next call.
    [FramePath]
    public LinkRead TryRead(out ReadOnlySpan<byte> bytes, bool isAside = false)
    {
        bytes = default;
        if (!hasEnded && Volatile.Read(ref reading) == Idle)
            StartReading(isAside);
        if (hasEnded)
            return LinkRead.Ended;
        if (Volatile.Read(ref reading) != Done)
            return LinkRead.Nothing;
        reading = Idle;
        var length = 0;
        try
        {
            length = read.GetResult();
        }
        catch (Exception failed)
        {
            Failure = failed;
        }
        hasEnded = length == 0;
        bytes = incoming.AsSpan(0, length);
        return hasEnded ? LinkRead.Ended : LinkRead.Bytes;
    }

    // What was read held a secret.
    public void Wipe() => CryptographicOperations.ZeroMemory(incoming);

    // One write at a time. The bytes are the link's until FinishedWriting says so.
    public void Write(ReadOnlyMemory<byte> bytes) => StartWriting(bytes, isEnd: false);

    public void EndWriting() => StartWriting(default, isEnd: true);

    // True once for each write that is over, whether it went well or not.
    [FramePath]
    public bool FinishedWriting()
    {
        if (Volatile.Read(ref writing) != Done)
            return false;
        writing = Idle;
        try
        {
            write.GetResult();
        }
        catch (Exception)
        {
            HasFailedToWrite = true;
        }
        return true;
    }

    // A read or write still under way then fails.
    public void Dispose()
    {
        Interlocked.Exchange(ref isLetGo, 1);
        transport.Dispose();
        TakeResults();
    }

    void OnRead() => OnDone(ref reading);

    void OnWritten() => OnDone(ref writing);

    void OnDone(ref int state)
    {
        Interlocked.Exchange(ref state, Done);
        if (Volatile.Read(ref isLetGo) != 0)
            TakeResults();
        ready();
    }

    // Nobody asks for them any more, and the runtime reports an exception that nobody takes.
    void TakeResults()
    {
        try
        {
            if (Interlocked.CompareExchange(ref reading, Idle, Done) == Done)
                read.GetResult();
        }
        catch (Exception) { }
        try
        {
            if (Interlocked.CompareExchange(ref writing, Idle, Done) == Done)
                write.GetResult();
        }
        catch (Exception) { }
    }

    [FramePath]
    void StartReading(bool isAside)
    {
        try
        {
            // Told at once, on whatever thread: the caller's context may wait for this very link.
            read = transport.ReadAsync(incoming, isAside).ConfigureAwait(false).GetAwaiter();
        }
        catch (Exception failed)
        {
            Failure = failed;
            hasEnded = true;
            return;
        }
        reading = Waiting;
        if (read.IsCompleted)
            reading = Done;
        else
            read.UnsafeOnCompleted(onRead);
    }

    [FramePath]
    void StartWriting(ReadOnlyMemory<byte> bytes, bool isEnd)
    {
        if (IsWriting)
            throw new InvalidOperationException("the write before this one is not over");
        try
        {
            write = (isEnd ? transport.EndWritingAsync() : transport.WriteAsync(bytes))
                .ConfigureAwait(false)
                .GetAwaiter();
        }
        catch (Exception error)
        {
            write = ValueTask.FromException(error).ConfigureAwait(false).GetAwaiter();
        }
        writing = Waiting;
        if (write.IsCompleted)
            writing = Done;
        else
            write.UnsafeOnCompleted(onWritten);
    }
}
