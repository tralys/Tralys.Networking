using Tralys.Networking.Links;
using Tralys.Networking.Records;

namespace Tralys.Networking.Testing;

// A link over TLS whose bytes are held both ways. What it took before it was let go of still arrives, as what a system has in its buffers does.
sealed class HeldLink : ILinkTransport
{
    readonly BadLine line;
    readonly ILinkTransport inner;
    readonly HeldBytes up;
    readonly HeldBytes down;
    readonly TaskCompletionSource letGo = new();

    public HeldLink(BadLine line, SimLine up, SimLine down, ILinkTransport inner)
    {
        (this.line, this.inner) = (line, inner);
        (this.up, this.down) = (new HeldBytes(line, up), new HeldBytes(line, down));
        _ = Run();
    }

    public ValueTask<int> ReadAsync(Memory<byte> target, bool isAside) => down.TakeAsync(target);

    public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes) => up.PutAsync(bytes);

    public ValueTask EndWritingAsync()
    {
        up.End();
        return default;
    }

    public void Dispose()
    {
        up.End();
        letGo.TrySetResult();
    }

    async Task Run()
    {
        line.CountUnpumped(1);
        var reading = ReadOn();
        await WriteOn().ConfigureAwait(false);
        await letGo.Task.ConfigureAwait(false);
        inner.Dispose();
        await reading.ConfigureAwait(false);
        line.CountUnpumped(-1);
    }

    async Task WriteOn()
    {
        var bytes = new byte[RecordCore.LargestWrite];
        try
        {
            while (await up.TakeAsync(bytes).ConfigureAwait(false) is > 0 and var length)
                await inner.WriteAsync(bytes.AsMemory(0, length)).ConfigureAwait(false);
            await inner.EndWritingAsync().ConfigureAwait(false);
        }
        // Then reading fails as well, and that is told.
        catch (Exception) { }
    }

    async Task ReadOn()
    {
        var bytes = new byte[RecordCore.LargestWrite];
        Exception? failure = null;
        try
        {
            // Aside, or it would unpack on the thread that pumps, which may be the one that got here.
            while (
                await inner.ReadAsync(bytes, isAside: true).ConfigureAwait(false)
                    is > 0
                        and var length
            )
                await down.PutAsync(bytes.AsMemory(0, length)).ConfigureAwait(false);
        }
        catch (Exception failed)
        {
            failure = failed;
        }
        down.End(failure);
    }
}
