using System.Security.Cryptography;

namespace Tralys.Networking.Dialling;

internal enum Reading
{
    NeedsMore,
    Message,
    Broken,
}

// Collects one prologue message at a time, and leaves alone what follows it.
internal sealed class PrologueReader : IDisposable
{
    readonly byte[] buffer = GC.AllocateArray<byte>(
        Prologue.HeaderSize + Prologue.LargestBody,
        pinned: true
    );
    int filled;
    int bodyLength = -1;
    bool isRead;

    public PrologueKind Kind { get; private set; }

    public Span<byte> Body => buffer.AsSpan(Prologue.HeaderSize, bodyLength);

    public Reading Read(ref ReadOnlySpan<byte> bytes)
    {
        if (isRead)
            Forget();
        if (!Fill(ref bytes, Prologue.HeaderSize))
            return Reading.NeedsMore;
        if (bodyLength < 0)
        {
            if (
                !Prologue.TryReadHeader(
                    buffer.AsSpan(0, Prologue.HeaderSize),
                    out var kind,
                    out var length
                )
            )
                return Reading.Broken;
            (Kind, bodyLength) = (kind, length);
        }
        if (!Fill(ref bytes, Prologue.HeaderSize + bodyLength))
            return Reading.NeedsMore;
        isRead = true;
        return Reading.Message;
    }

    public void Dispose() => Forget();

    bool Fill(ref ReadOnlySpan<byte> bytes, int upTo)
    {
        var taken = Math.Min(bytes.Length, Math.Max(0, upTo - filled));
        bytes[..taken].CopyTo(buffer.AsSpan(filled));
        bytes = bytes[taken..];
        filled += taken;
        return filled >= upTo;
    }

    // A Welcome holds the packet keys' secrets.
    void Forget()
    {
        CryptographicOperations.ZeroMemory(buffer.AsSpan(0, filled));
        filled = 0;
        bodyLength = -1;
        isRead = false;
    }
}
