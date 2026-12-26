using System.Threading.Channels;
using Tralys.Networking.Dialling;
using Tralys.Networking.Links;
using Tralys.Networking.Packets;
using Tralys.Networking.Records;

namespace Tralys.Networking.Tests.Endpoints;

// A client that is past TLS and does what its test says: its bytes come as they are given, and it may stop taking any.
sealed class ScriptedLink : ILinkTransport
{
    static readonly Hello hello = new(Prologue.Version, 262_144, "test", [], []);

    readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>();
    TaskCompletionSource? never;
    byte[] rest = [];

    public bool TakesBytes { get; set; } = true;
    public bool TalksWithoutEnd { get; set; }
    public int Reads { get; private set; }

    // Where the last read was asked to put what comes.
    public ReadOnlyMemory<byte> ReadsInto { get; private set; }
    public bool IsLetGo { get; private set; }

    // What it was given to write, where the server keeps it, and what that held then.
    public List<(ReadOnlyMemory<byte> There, byte[] Was)> Written { get; } = [];

    public void Say(byte[] bytes) => incoming.Writer.TryWrite(bytes);

    public void SayHello() => Say(Prologue.Write(hello));

    // The first record of a session, and one that asks for an answer.
    public void SayParameters()
    {
        var bytes = new byte[100];
        var writer = new FrameWriter(bytes.AsSpan(1));
        TransportParameters.Write(ref writer, isServer: false, 262_144);
        bytes[0] = (byte)writer.At;
        Say(bytes[..(1 + writer.At)]);
    }

    public void Ping(long number)
    {
        var bytes = new byte[100];
        var writer = new FrameWriter(bytes.AsSpan(1));
        writer.Put(QmuxFrameType.Ping);
        writer.Put(number);
        bytes[0] = (byte)writer.At;
        Say(bytes[..(1 + writer.At)]);
    }

    public async ValueTask<int> ReadAsync(Memory<byte> target, bool isAside)
    {
        Reads++;
        ReadsInto = target;
        if (TalksWithoutEnd)
        {
            target.Span[0] = 1;
            return 1;
        }
        if (rest.Length == 0)
            rest = await incoming.Reader.ReadAsync();
        var length = Math.Min(rest.Length, target.Length);
        rest.AsSpan(0, length).CopyTo(target.Span);
        rest = rest[length..];
        return length;
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes)
    {
        Written.Add((bytes, bytes.ToArray()));
        return TakesBytes ? default : new((never ??= new()).Task);
    }

    public void FinishWriting() => never?.TrySetResult();

    public ValueTask EndWritingAsync() => default;

    public void Dispose()
    {
        IsLetGo = true;
        incoming.Writer.TryComplete();
        never?.TrySetException(new IOException("let go"));
    }
}
