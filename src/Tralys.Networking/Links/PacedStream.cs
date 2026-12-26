using System.Runtime.CompilerServices;

namespace Tralys.Networking.Links;

// How much framing the thread that asks for bytes unpacks itself: so much at once, and so much a second.
internal readonly record struct InPlace(int Most, int PerSecond)
{
    // Where TLS lies above: a whole record of it, which is no payload until its last byte is there.
    const int Record = 17 * 1_024;

    public static readonly InPlace ServedTls = new(Record, 16 * 1_024);
    public static readonly InPlace ServedWebSocket = new(1_024, 16 * 1_024);

    // Whoever dialled holds nobody else up, and may ask only once a frame.
    public static readonly InPlace Dialled = new(Record, 128 * 1_024);
}

// A peer may send framing without end, with or without payload between, and whatever unpacks it goes on reading for as long.
internal class PacedStream(Stream inner, TimeProvider time, InPlace allowed) : LinkedStream(inner)
{
    const int MostAtOnce = 32 * 1_024;

    Framing inPlace = new(allowed.PerSecond, time);
    Framing atOnce = new(128 * 1_024, time);

    // Then it is unpacked beside the thread that asks. Any other read has to end there, or whoever asks once a frame gets one a frame.
    public bool BringsMuchFraming { get; private set; }

    // Task.Yield would come back to the context of whoever pumps.
    public static ConfiguredTaskAwaitable LeaveThread() =>
        Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

    public void Delivered(int payload)
    {
        inPlace.Take(payload);
        atOnce.Take(payload);
    }

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        // Judged here alone: whoever asks for more has unpacked what came before, and until then payload would pass for framing.
        BringsMuchFraming = inPlace.IsOver(allowed.Most);
        var reading = BringsMuchFraming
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
        inPlace.Add(length);
        atOnce.Add(length);
        return length;
    }

    async ValueTask<int> ReadAsideAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        await LeaveThread();
        if (atOnce.IsOver(MostAtOnce))
            await Task.Delay(atOnce.Until(MostAtOnce), time, cancellationToken)
                .ConfigureAwait(false);
        return await Inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    // What has come and is no payload, less what may come in the time that has passed.
    struct Framing(int perSecond, TimeProvider time)
    {
        long bytes;
        long settledAt = time.GetTimestamp();

        public void Add(int length) => bytes += length;

        public void Take(int payload) => bytes = Math.Max(0, bytes - payload);

        public bool IsOver(int most)
        {
            if (bytes <= most)
                return false;
            var now = time.GetTimestamp();
            var allowed = time.GetElapsedTime(settledAt, now).TotalSeconds * perSecond;
            settledAt = now;
            bytes = (long)Math.Max(0, bytes - allowed);
            return bytes > most;
        }

        public readonly TimeSpan Until(int most) =>
            TimeSpan.FromSeconds((bytes - most) / (double)perSecond);
    }
}
