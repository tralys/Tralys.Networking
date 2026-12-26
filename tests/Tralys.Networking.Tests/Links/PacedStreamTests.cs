using System.Buffers;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using Tralys.Networking.Links;
using Tralys.Networking.WebSockets;

namespace Tralys.Networking.Tests.Links;

[ParallelGroup(RealTime.Group)]
public class PacedStreamTests
{
    // Whether this thread is the one that asked the link for bytes, and has not got it back yet.
    [ThreadStatic]
    static bool isAsking;

    static ValueTask<int> Ask(ILinkTransport link, Memory<byte> target, bool isAside)
    {
        isAsking = true;
        try
        {
            return link.ReadAsync(target, isAside);
        }
        finally
        {
            isAsking = false;
        }
    }

    // Once given bytes it has them all there at once, and after them the peer says no more.
    sealed class Scripted(Stream inner) : LinkedStream(inner)
    {
        ReadOnlyMemory<byte>? given;

        public MemoryStream? Kept { get; set; }
        public int Taken { get; private set; }
        public int TakenByAsker { get; private set; }
        public TaskCompletionSource IsRead { get; } = new();

        public void Give(ReadOnlyMemory<byte> bytes) => given = bytes;

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (given is not { } left)
                return Inner.ReadAsync(buffer, cancellationToken);
            if (left.IsEmpty)
            {
                IsRead.TrySetResult();
                return new(new TaskCompletionSource<int>().Task);
            }
            var length = Math.Min(left.Length, buffer.Length);
            left[..length].CopyTo(buffer);
            given = left[length..];
            Taken += length;
            TakenByAsker += isAsking ? length : 0;
            return new(length);
        }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (Kept is null)
                return Inner.WriteAsync(buffer, cancellationToken);
            Kept.Write(buffer.Span);
            return default;
        }
    }

    // Time stands still but for those who wait, and each is let go once the test says so.
    sealed class Waits : TimeProvider, IDisposable
    {
        readonly SemaphoreSlim asked = new(0);
        long at;
        (TimerCallback Callback, object? State, TimeSpan For) last;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public TimeSpan Passed => TimeSpan.FromTicks(Volatile.Read(ref at));

        public override long GetTimestamp() => Volatile.Read(ref at);

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            last = (callback, state, dueTime);
            asked.Release();
            return new Timer();
        }

        public Task Next() => asked.WaitAsync();

        public void Pass(TimeSpan time) => Interlocked.Add(ref at, time.Ticks);

        public void Dispose() => asked.Dispose();

        public void Pass()
        {
            var (callback, state, wait) = last;
            Pass(wait);
            callback(state);
        }

        sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() { }

            public ValueTask DisposeAsync() => default;
        }
    }

    // Tells on whose thread it was filled.
    sealed class Watched(int size) : MemoryManager<byte>
    {
        readonly byte[] bytes = new byte[size];

        public int FilledByAsker { get; private set; }

        public override Span<byte> GetSpan()
        {
            FilledByAsker += isAsking ? 1 : 0;
            return bytes;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin() { }

        protected override void Dispose(bool disposing) { }
    }

    [Test]
    [DisplayName(
        "H3, H4: pings without end cost the thread that reads a WebSocket next to nothing, a stranger's nothing at all, whatever comes between them, and are read no faster than 128 KiB a second: a stranger's $isStranger, $payload bytes of payload after every $pings"
    )]
    [Arguments(true, 2_800, 0, 0)]
    [Arguments(false, 2_800, 0, 1_500)]
    [Arguments(false, 160, 4_400, 15_000)]
    public async Task Pings(bool isStranger, int pings, int payload, int mostInPlace)
    {
        byte[] ping = [0x89, 0x80, 0, 0, 0, 0];
        byte[] message =
            payload == 0
                ? []
                :
                [
                    0x82,
                    0xFE,
                    (byte)(payload >> 8),
                    (byte)payload,
                    0,
                    0,
                    0,
                    0,
                    .. new byte[payload],
                ];
        byte[] round = [.. Enumerable.Repeat(ping, pings).SelectMany(one => one), .. message];
        using var time = new Waits();
        var below = new Scripted(Stream.Null);
        below.Give(Enumerable.Repeat(round, 84_000 / pings).SelectMany(one => one).ToArray());
        using var link = WebSocketTransport.Serve(below, time);
        var wait = time.Next();
        var got = 0;
        while (time.Passed < TimeSpan.FromSeconds(1) && !below.IsRead.Task.IsCompleted)
        {
            var reading = Ask(link, new byte[16_384], isStranger).AsTask();
            while (
                await Task.WhenAny(reading, wait, below.IsRead.Task) == wait
                && time.Passed < TimeSpan.FromSeconds(1)
            )
            {
                wait = time.Next();
                time.Pass();
            }
            got += reading.IsCompletedSuccessfully ? await reading : 0;
        }

        await Assert.That(below.TakenByAsker).IsLessThanOrEqualTo(mostInPlace);
        await Assert.That(below.Taken - got).IsBetween(155_000, 175_000);
    }

    [Test]
    [DisplayName(
        "H3, H4: $what on a TLS link are read at once by the thread that asks: $isInPlace, and held back where they bring little: $isHeldBack"
    )]
    [Arguments("five hundred records of 1,000 bytes", 500, 1_000, 0, false, true, false)]
    [Arguments("a stranger's", 500, 1_000, 0, true, false, false)]
    [Arguments("three thousand records of one byte", 3_000, 1, 0, false, false, true)]
    [Arguments("three thousand a second, dialled,", 3_000, 1_000, 3_000, false, true, false)]
    public async Task Records(
        string what,
        int records,
        int each,
        int perSecond,
        bool isStranger,
        bool isInPlace,
        bool isHeldBack
    )
    {
        var size = records * each;
        using var certificates = new Certificates();
        using var certificate = certificates.Issue("localhost");
        using var listener = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Stream,
            ProtocolType.Tcp
        );
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        using var near = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Stream,
            ProtocolType.Tcp
        );
        await near.ConnectAsync(listener.LocalEndPoint ?? throw new InvalidOperationException());
        using var far = await listener.AcceptAsync();
        using var time = new Waits();
        var (nearBelow, farBelow) = (
            new Scripted(new NetworkStream(near)),
            new Scripted(new NetworkStream(far))
        );
        var (nearTls, farTls) = (
            new TlsStream(nearBelow, time, InPlace.Dialled),
            new TlsStream(farBelow, time, perSecond > 0 ? InPlace.Dialled : InPlace.ServedTls)
        );
        await Task.WhenAll(
            nearTls.AuthenticateAsClientAsync(TlsSettings.ForClient("localhost", [])),
            farTls.AuthenticateAsServerAsync(
                TlsSettings.ForServer(
                    SslStreamCertificateContext.Create(certificate, null, offline: true)
                )
            )
        );
        nearBelow.Kept = new MemoryStream();
        for (var i = 0; i < records; i++)
            await nearTls.WriteAsync(new byte[each]);
        farBelow.Give(nearBelow.Kept.ToArray());
        using var link = new TlsTransport(far, farTls);
        var target = new Watched(16_384);
        var waits = time.Next();
        var (got, reads, inPlace) = (0, 0, 0);
        while (got < size && !waits.IsCompleted)
        {
            var reading = Ask(link, target.Memory, isStranger).AsTask();
            reads++;
            inPlace += reading.IsCompleted ? 1 : 0;
            await Task.WhenAny(reading, waits);
            if (!reading.IsCompletedSuccessfully)
                continue;
            var length = await reading;
            got += length;
            if (perSecond > 0)
                time.Pass(TimeSpan.FromSeconds((double)length / each / perSecond));
        }

        await Assert.That(got < size).IsEqualTo(isHeldBack);
        // A read aside may be over by the time anybody looks.
        if (isInPlace)
            await Assert.That(inPlace).IsEqualTo(reads);
        await Assert.That(target.FilledByAsker > 0).IsEqualTo(!isStranger);
    }
}
