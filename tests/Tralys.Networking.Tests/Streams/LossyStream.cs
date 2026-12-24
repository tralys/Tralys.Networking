using Tralys.Networking.Boundary;
using Tralys.Networking.Streams;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Boundary;

namespace Tralys.Networking.Tests.Streams;

sealed class LossyStream
{
    const int MostRanges = 3;

    readonly SimRandom rng;
    readonly NetLimits limits;
    readonly PoisoningPool<Hardware> receivePool = new();
    readonly Sender end;
    readonly SendStream sender;
    readonly ReceiveBuffer receiver;
    readonly Queue<byte[]> expected = new();
    readonly List<Packet> inFlight = [];
    readonly List<long> limitsInFlight = [];
    readonly int largestPacket;
    readonly int lossPercent;
    long now;

    sealed record Packet(List<(Interval Range, byte[] Bytes)> Pieces);

    public LossyStream(ulong seed)
    {
        rng = new SimRandom(seed);
        limits = SmallestFor(rng.Chance(50) ? rng.Below(200) : rng.Below(20_000));
        largestPacket = rng.Chance(30) ? rng.Between(1, 8) : rng.Between(20, 1200);
        lossPercent = rng.Below(40);
        end = new Sender(limits.Queue, limits.Window);
        sender = end.Stream;
        receiver = new ReceiveBuffer(receivePool, limits, limits.Window);
    }

    public int Delivered { get; private set; }
    public int Refused { get; private set; }

    public void Run(int steps)
    {
        for (var step = 0; step < steps; step++)
        {
            now += rng.Below(2_000);
            switch (rng.Below(10))
            {
                case 0 or 1:
                    Append();
                    break;
                case 2:
                    Flush();
                    break;
                case 3 or 4 or 5:
                    Send(rng.Between(1, 20));
                    break;
                case 6 or 7 or 8:
                    for (var i = rng.Between(1, 20); i > 0 && inFlight.Count > 0; i--)
                        Arrive(rng.Below(inFlight.Count), lossPercent);
                    break;
                default:
                    ExchangeLimits(lossPercent);
                    Read(rng.Below(4));
                    break;
            }
        }
        Drain();
    }

    static NetLimits SmallestFor(int message)
    {
        var framed = message + Varint.Size(message);
        var window = framed;
        while (window < framed + Math.Max(1, window / 4))
            window++;
        var limits = new NetLimits(window, message, framed + (2 * Block.Size));
        limits.Validate(nameof(limits));
        return limits;
    }

    void Append()
    {
        var message = new byte[rng.Below(limits.LargestMessage + 1)];
        rng.Fill(message);
        if (end.Held + Varint.Size(message.Length) + message.Length > limits.Queue)
            return;
        Require(end.Append(message), "an append under the cap was refused");
        expected.Enqueue(message);
    }

    void Flush()
    {
        end.Flush(now);
    }

    void Send(int packets)
    {
        for (; packets > 0 && sender.TryPeek(out _); packets--)
        {
            var packet = new Packet([]);
            var room = rng.Between(1, largestPacket);
            while (room > 0 && packet.Pieces.Count < MostRanges && sender.TryPeek(out var next))
            {
                var part = next with { End = Math.Min(next.End, next.Start + room) };
                var bytes = new byte[part.Length];
                end.CopyTo(part.Start, bytes);
                sender.MarkSent(part);
                packet.Pieces.Add((part, bytes));
                room -= bytes.Length;
            }
            inFlight.Add(packet);
        }
    }

    void Arrive(int index, int loss)
    {
        var packet = inFlight[index];
        inFlight.RemoveAt(index);
        if (rng.Chance(loss))
        {
            ReportLost(packet);
            return;
        }
        var isKept = true;
        for (var copies = rng.Chance(5) ? 2 : 1; copies > 0; copies--)
            foreach (var (range, bytes) in packet.Pieces)
            {
                var receipt = receiver.Write(range.Start, bytes);
                Require(receipt != Receipt.PastLimit, "the sender passed the limit it was given");
                isKept &= receipt == Receipt.Kept;
            }
        if (!isKept)
        {
            Refused++;
            ReportLost(packet);
            return;
        }
        if (rng.Chance(loss))
        {
            ReportLost(packet);
            if (rng.Chance(50))
                return;
        }
        foreach (var (range, _) in packet.Pieces)
            sender.OnConfirmed(range);
    }

    void ReportLost(Packet packet)
    {
        foreach (var (range, _) in packet.Pieces)
            sender.OnLost(range);
    }

    void ExchangeLimits(int loss)
    {
        if (receiver.TryTakeLimit(out var limit))
            limitsInFlight.Add(limit);
        if (limitsInFlight.Count == 0)
            return;
        var index = rng.Below(limitsInFlight.Count);
        if (rng.Chance(loss))
            receiver.OnLimitLost(limitsInFlight[index]);
        else
            sender.OnLimit(limitsInFlight[index]);
        limitsInFlight.RemoveAt(index);
    }

    void Read(int messages)
    {
        for (; messages > 0; messages--)
        {
            var next = receiver.Peek(out var length);
            Require(next != NextMessage.TooLarge, "a length was read wrong");
            if (next == NextMessage.None)
                return;
            var message = new byte[length];
            receiver.Take(message);
            Require(expected.Count > 0, "a message nobody sent");
            Require(
                message.AsSpan().SequenceEqual(expected.Dequeue()),
                $"message {Delivered} differs from what was appended"
            );
            Delivered++;
        }
    }

    void Drain()
    {
        Flush();
        for (var round = 0; expected.Count > 0 || end.Held > 0; round++)
        {
            Require(round < 20_000, $"stalled with {expected.Count} messages undelivered");
            Send(50);
            while (inFlight.Count > 0)
                Arrive(0, 0);
            ExchangeLimits(0);
            Read(int.MaxValue);
        }
        end.Reclaim();
        Require(end.Pool.Rented <= 2, $"{end.Pool.Rented} send blocks held with nothing to send");
        Require(receivePool.Rented <= 1, $"{receivePool.Rented} receive blocks held when empty");
        end.End();
        receiver.ReturnAll();
        Require(end.Pool.Rented == 0 && receivePool.Rented == 0, "blocks were not given back");
    }

    static void Require(bool holds, string otherwise)
    {
        if (!holds)
            throw new InvalidOperationException(otherwise);
    }
}
