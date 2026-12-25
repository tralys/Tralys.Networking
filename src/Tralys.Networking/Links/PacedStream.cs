using System.Runtime.CompilerServices;

namespace Tralys.Networking.Links;

// A peer may send framing without payload for ever, and whatever unpacks it goes on reading for as long.
internal class PacedStream(Stream inner, TimeProvider time) : LinkedStream(inner)
{
    // Holds a whole TLS record, which is no payload until its last byte is there.
    const int MostInPlace = 17 * 1_024;
    const int MostAtOnce = 32 * 1_024;
    const int BytesPerSecond = 16 * 1_024;

    // Each byte of payload pays for this many of framing, so that no honest sender of small messages is held back.
    const int Worth = 4;

    long framing;
    long settledAt = time.GetTimestamp();

    // Then it is unpacked beside the thread that asks. Any other read has to end there, or whoever asks once a frame gets one a frame.
    public bool BringsLittle => framing > MostInPlace && Settle() > MostInPlace;

    // Task.Yield would come back to the context of whoever pumps.
    public static ConfiguredTaskAwaitable LeaveThread() =>
        Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

    public void Delivered(int payload) => framing = Math.Max(0, framing - ((long)Worth * payload));

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        var reading = BringsLittle
            ? ReadAsideAsync(buffer, cancellationToken)
            : Inner.ReadAsync(buffer, cancellationToken);
        return reading.IsCompletedSuccessfully
            ? new ValueTask<int>(Count(reading.Result))
            : CountAsync(reading);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    protected virtual async ValueTask<int> CountAsync(ValueTask<int> reading) =>
        Count(await reading.ConfigureAwait(false));

    protected int Count(int length)
    {
        framing += length;
        return length;
    }

    async ValueTask<int> ReadAsideAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        await LeaveThread();
        if (framing > MostAtOnce)
            await Task.Delay(
                    TimeSpan.FromSeconds((framing - MostAtOnce) / (double)BytesPerSecond),
                    time,
                    cancellationToken
                )
                .ConfigureAwait(false);
        return await Inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    long Settle()
    {
        var now = time.GetTimestamp();
        var allowed = time.GetElapsedTime(settledAt, now).TotalSeconds * BytesPerSecond;
        settledAt = now;
        return framing = (long)Math.Max(0, framing - allowed);
    }
}
