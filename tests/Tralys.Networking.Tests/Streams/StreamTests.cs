using Tralys.Networking.Boundary;
using Tralys.Networking.Streams;
using Tralys.Networking.Tests.Boundary;

namespace Tralys.Networking.Tests.Streams;

public class StreamTests
{
    [Test]
    [DisplayName(
        "However many messages wait for the loop, none is said to have come later than it did"
    )]
    public async Task ManyWaiting()
    {
        var pool = new PoisoningPool<Hardware>();
        var receiving = new ReceiveBuffer(pool, new(262_144, 65_536, 2_097_152), 262_144);
        for (var i = 0; i < 100; i++)
        {
            receiving.Write(2 * i, [1, (byte)i]);
            receiving.MarkWaiting(i);
        }
        var times = new List<long>();
        while (receiving.Peek(out _) == NextMessage.Ready)
        {
            times.Add(receiving.ArrivedAt(now: 1_000));
            receiving.Drop();
        }

        await Assert.That(times.Count).IsEqualTo(100);
        await Assert.That(times.Index().All(one => one.Item <= one.Index)).IsTrue();
        await Assert.That(times[60]).IsEqualTo(60);
    }

    [Test]
    [DisplayName("Nor is any when the loop takes a few between two that arrive")]
    public async Task WaitingBehindAFew()
    {
        var pool = new PoisoningPool<Hardware>();
        var receiving = new ReceiveBuffer(pool, new(262_144, 65_536, 2_097_152), 262_144);
        var times = new List<long>();
        for (var i = 0; i < 300; i++)
        {
            receiving.Write(2 * i, [1, (byte)i]);
            receiving.MarkWaiting(i);
            if (i % 100 == 99)
                Take(5);
        }
        Take(300);

        await Assert.That(times.Count).IsEqualTo(300);
        await Assert.That(times.Index().All(one => one.Item <= one.Index)).IsTrue();

        void Take(int most)
        {
            for (; most > 0 && receiving.Peek(out _) == NextMessage.Ready; most--)
            {
                times.Add(receiving.ArrivedAt(now: 1_000));
                receiving.Drop();
            }
        }
    }

    [Test]
    [Category(Seeds.Category)]
    [DisplayName("RFC 9000 §2.2: Appended bytes arrive once and in order, every seed")]
    public async Task EverySeed()
    {
        var seeds = Seeds.Scaled(500);
        var failures = new List<string>();
        var delivered = 0;
        var refused = 0;
        foreach (var seed in seeds)
        {
            var stream = new LossyStream(seed);
            try
            {
                stream.Run(400);
            }
            catch (Exception e)
            {
                failures.Add($"seed {seed}: {e.Message}");
            }
            delivered += stream.Delivered;
            refused += stream.Refused;
        }

        await Assert.That(failures).IsEmpty();
        await Assert.That(delivered).IsGreaterThan(seeds.Length);
        await Assert.That(refused).IsGreaterThan(0);
    }

    [Test]
    [DisplayName("C4: Crossing the cap closes with Overflow and queues nothing of that message")]
    public async Task CapCloses()
    {
        var end = new Sender(cap: 1_000, limit: 10_000);
        var atTheCap = end.Append(new byte[998]);
        var held = end.Held;
        var past = end.Append([]);
        var reason = end.ClosedWith;
        var later = end.Append([]);

        await Assert.That(atTheCap && !past && !later).IsTrue();
        await Assert.That(held).IsEqualTo(1_000);
        await Assert.That(end.Held).IsEqualTo(1_000);
        await Assert.That(reason).IsEqualTo((uint)CloseCode.Overflow.Value);
    }

    [Test]
    [DisplayName("C4: An ack behind a gap frees no budget")]
    public async Task GapFreesNothing()
    {
        var end = new Sender(cap: 1_000, limit: 10_000);
        var sender = end.Stream;
        end.Append(new byte[998]);
        end.Flush(now: 0);
        sender.MarkSent(new Interval(0, 1_000));

        sender.OnConfirmed(new Interval(1, 1_000));
        var behindGap = end.Held;
        sender.OnConfirmed(new Interval(0, 1));

        await Assert.That(behindGap).IsEqualTo(1_000);
        await Assert.That(end.Held).IsEqualTo(0);
    }

    [Test]
    [DisplayName("RFC 9000 §4.1: A blocked sender stops at the limit to the byte and says so once")]
    public async Task BlockedSender()
    {
        var end = new Sender(cap: 10_000, limit: 100);
        var sender = end.Stream;
        end.Append(new byte[500]);
        end.Flush(now: 0);

        sender.TryPeek(out var allowed);
        var early = sender.TryTakeBlocked(out _);
        sender.MarkSent(allowed);
        var isStopped = !sender.TryPeek(out _);
        var said = sender.TryTakeBlocked(out var at);
        var again = sender.TryTakeBlocked(out _);
        sender.OnBlockedLost(at);
        var afterLoss = sender.TryTakeBlocked(out _);
        sender.OnLimit(200);
        sender.OnLimit(150);
        sender.TryPeek(out var raised);

        await Assert.That(allowed).IsEqualTo(new Interval(0, 100));
        await Assert.That(isStopped && !early && said && !again && afterLoss).IsTrue();
        await Assert.That(raised).IsEqualTo(new Interval(100, 200));
    }

    [Test]
    [DisplayName("RFC 9000 §4.1: One byte past the granted limit is refused as a violation")]
    public async Task PastTheLimit()
    {
        var receiver = Receiver(window: 12_000);
        var atTheLimit = receiver.Write(11_999, new byte[1]);
        var past = receiver.Write(11_999, new byte[2]);

        await Assert.That(atTheLimit).IsEqualTo(Receipt.Kept);
        await Assert.That(past).IsEqualTo(Receipt.PastLimit);
    }

    [Test]
    [DisplayName(
        "§6: At most window / 1,200 + 2 stretches are kept, and one without a gap always is"
    )]
    public async Task GapLimit()
    {
        var receiver = Receiver(window: 12_000);
        var kept = 0;
        while (receiver.Write(10 + (kept * 10L), new byte[1]) == Receipt.Kept)
            kept++;
        var touching = receiver.Write(11, new byte[1]);
        var unbroken = receiver.Write(0, new byte[1]);

        await Assert.That(kept).IsEqualTo(12);
        await Assert.That(touching).IsEqualTo(Receipt.Kept);
        await Assert.That(unbroken).IsEqualTo(Receipt.Kept);
        await Assert.That(receiver.Received).IsEqualTo(1);
    }

    [Test]
    [DisplayName(
        "§6: A message over the limit is known from its length alone, and Admit raises it"
    )]
    public async Task TooLarge()
    {
        var receiver = new ReceiveBuffer(
            new PoisoningPool<Hardware>(),
            new NetLimits(16_384, 8_192, 131_072),
            largestWindow: 262_144
        );
        var prefix = new byte[Varint.MaxSize];
        var size = Varint.Write(prefix, 8_193);
        receiver.Write(0, prefix.AsSpan(0, size));
        var before = receiver.Peek(out _);
        receiver.Admit(new NetLimits(262_144, 65_536, 2_097_152));
        var after = receiver.Peek(out _);
        var isRaised = receiver.TryTakeLimit(out var limit);

        await Assert.That(before).IsEqualTo(NextMessage.TooLarge);
        await Assert.That(after).IsEqualTo(NextMessage.None);
        await Assert.That(isRaised).IsTrue();
        await Assert.That(limit).IsEqualTo(262_144);
    }

    [Test]
    [DisplayName("Room: 16 KiB less what is unsent, or any size when all flushed is sent")]
    public async Task Room()
    {
        const int free = 16 * 1024;
        var end = new Sender(cap: 1 << 20, limit: 1 << 20);
        var sender = end.Stream;
        end.Append(new byte[4_998]);
        var unflushed = end.Room;
        end.Flush(now: 0);
        var flushed = end.Room;
        end.Append(new byte[free]);
        end.Flush(now: 0);
        var full = end.Room;
        sender.TryPeek(out var all);
        end.MarkSent(all);
        var unconfirmed = end.Room;

        await Assert.That(unflushed).IsEqualTo(int.MaxValue);
        await Assert.That(flushed).IsEqualTo(free - 5_000);
        await Assert.That(full).IsEqualTo(0);
        await Assert.That(unconfirmed).IsEqualTo(int.MaxValue);
    }

    [Test]
    [DisplayName("Limits: window $window, message $message, cap $cap is valid: $isValid")]
    [Arguments(10_922, 8_190, 16_384, true)]
    [Arguments(10_921, 8_190, 16_384, false)]
    [Arguments(10_922, 8_190, 16_383, false)]
    public async Task Validation(int window, int message, int cap, bool isValid)
    {
        var limits = new NetLimits(window, message, cap);
        if (isValid)
            await Assert.That(Validate).ThrowsNothing();
        else
            await Assert.That(Validate).Throws<ArgumentException>();

        void Validate() => limits.Validate(nameof(limits));
    }

    [Test]
    [DisplayName("A stream allocates nothing once warm, losses included")]
    public async Task AllocatesNothing()
    {
        var limits = new NetLimits(262_144, 65_536, 2_097_152);
        var end = new Sender(limits.Queue, limits.Window);
        var sender = end.Stream;
        var receiver = new ReceiveBuffer(new PoisoningPool<Hardware>(), limits, limits.Window);
        var message = new byte[900];
        var packet = new byte[1_100];
        var round = 0;

        var perCall = Allocations.PerCall(() =>
        {
            round++;
            for (var i = 0; i < 8; i++)
                end.Append(message);
            end.Flush(round * 1_000);
            for (var sent = 0; sender.TryPeek(out var next); sent++)
            {
                var part = next with { End = Math.Min(next.End, next.Start + packet.Length) };
                var bytes = packet.AsSpan(0, (int)part.Length);
                end.CopyTo(part.Start, bytes);
                sender.MarkSent(part);
                if (sent % 5 == 1)
                {
                    sender.OnLost(part);
                    continue;
                }
                receiver.Write(part.Start, bytes);
                sender.OnConfirmed(part);
            }
            while (receiver.Peek(out var length) == NextMessage.Ready)
                receiver.Take(packet.AsSpan(0, length));
            if (receiver.TryTakeLimit(out var limit))
                sender.OnLimit(limit);
        });

        await Assert.That(perCall).IsEqualTo(0);
        await Assert.That(end.ClosedWith).IsNull();
        await Assert.That(end.Held).IsEqualTo(0);
    }

    static ReceiveBuffer Receiver(int window) =>
        new(new PoisoningPool<Hardware>(), new NetLimits(window, 1_000, 100_000), window);
}
