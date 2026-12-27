using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Tralys.Networking.Packets;
using Tralys.Networking.Paths;
using Tralys.Networking.Speed;

namespace Tralys.Networking.Engine;

internal struct PacketContent()
{
    const int MostPieces = 4;

    Storage pieces;
    int count;

    public AckReport? Report;
    public long Limit = -1;
    public long BlockedAt = -1;
    public long IdSequence = -1;
    public bool IsAnswer;
    public bool IsHandshakeDone;

    public readonly bool IsFull => count == MostPieces;
    public readonly bool IsEliciting =>
        count > 0 || Limit >= 0 || BlockedAt >= 0 || IdSequence >= 0 || IsHandshakeDone;

    [UnscopedRef]
    public readonly ReadOnlySpan<Interval> Pieces => ((ReadOnlySpan<Interval>)pieces)[..count];

    public void Add(Interval piece) => pieces[count++] = piece;

    [InlineArray(MostPieces)]
    struct Storage
    {
        Interval first;
    }
}

internal enum PacketKind
{
    AckOnly,

    // Sent to find or prove a path. It says nothing of the path in use, and is never sent again.
    Probing,

    // Needs an ack, but holds nothing to send again. It must not keep pushing back the timeout of the data before it.
    Ping,
    Eliciting,
}

// What of ours an ack has reached: on the path in use, or only on an earlier one or before the network was said to have changed.
internal enum Heard
{
    Nothing,
    Elsewhere,
    OnPath,
}

internal readonly record struct AckNews(Heard Heard, bool IsSampled);

internal interface IPacketOutcomes
{
    void OnAcknowledged(in PacketContent content);

    void OnLost(in PacketContent content);
}

[FramePath]
internal sealed class LossRecovery(
    SpeedControl speed,
    IPacketOutcomes outcomes,
    EntropySource entropy,
    long firstNumber
)
{
    const int PacketThreshold = 3;
    const int ProbesPerTimeout = 2;
    const int PersistentTimeouts = 3;
    const int NarrowRoundTrips = 3;
    const int MostDoublings = 12;
    const int SkipWithin = 512;
    const int SkippedKept = 512;

    // Of all numbers, on average.
    public const double SkippedShare = 2.0 / (SkipWithin + 1);
    const int AckOnlyKept = 64;
    const int LostKept = 4_096;

    Record[] records = new Record[32];
    SettledPacket[] acknowledged = new SettledPacket[32];
    SettledPacket[] lost = new SettledPacket[8];
    int acknowledgedCount;
    int lostCount;

    long oldest = firstNumber;
    long answeredBelow = firstNumber;

    // Drawn anew from each skip. With one to every block of numbers, a peer that has seen it could ack the rest of the block unread.
    long skipAt = firstNumber + DrawSkip(entropy);
    long order;
    long largestOrder = -1;
    long lastElicitingAt;
    long armedBy;
    long narrowSince = Micros.Never;
    int narrowSize;
    long lossAt = Micros.Never;
    long heardFrom;
    int epoch;
    int eliciting;
    int timeouts;

    enum PacketState : byte
    {
        Settled,
        Skipped,
        AckOnly,
        InFlight,
        Lost,

        // Under way as the path changed, and its data sent again at once. Nobody has judged it lost.
        Left,
        Probing,
    }

    struct Record
    {
        public PacketContent Content;
        public long Order;
        public long SentAt;
        public long LostAt;
        public int Size;
        public int Epoch;
        public PacketState State;
    }

    public RoundTrip RoundTrip { get; } = new();
    public long NextNumber { get; private set; } = firstNumber;
    public long LargestAcknowledged { get; private set; } = -1;
    public long InFlight { get; private set; }

    // When the newest of what the peer has acknowledged was sent.
    public long AnsweredAt { get; private set; }
    public long Unanswered => NextNumber - answeredBelow;
    public long Remembered => NextNumber - oldest;
    public int ProbesDue { get; private set; }
    public long Lost { get; private set; }

    // How many remembered packets acks have made us look at.
    public long Walked { get; private set; }

    // Those of the lost that arrived after all.
    public long WronglyLost { get; private set; }

    public bool HasFullSizeArrived { get; private set; } = true;

    public long Deadline =>
        lossAt < Micros.Never ? lossAt
        : eliciting > 0 ? lastElicitingAt + (RoundTrip.Timeout << Math.Min(timeouts, MostDoublings))
        : Micros.Never;

    public long TakeNumber(long now)
    {
        Forget(now);
        while (true)
        {
            if (NextNumber - oldest == records.Length)
                Grow();
            if (NextNumber != skipAt)
                return NextNumber++;
            At(NextNumber++).State = PacketState.Skipped;
            skipAt = NextNumber + DrawSkip(entropy);
        }
    }

    public void OnSent(long number, int size, PacketKind kind, in PacketContent content, long now)
    {
        ref var record = ref At(number);
        record.Content = content;
        record.Order = order++;
        record.SentAt = now;
        record.Size = size;
        record.Epoch = epoch;
        record.State = kind switch
        {
            PacketKind.AckOnly => PacketState.AckOnly,
            PacketKind.Probing => PacketState.Probing,
            _ => PacketState.InFlight,
        };
        if (record.State != PacketState.InFlight)
            return;
        eliciting++;
        InFlight += size;
        if (kind != PacketKind.Ping || eliciting == 1)
            (lastElicitingAt, armedBy) = (now, number);
        ProbesDue = Math.Max(0, ProbesDue - 1);
        speed.OnSent(size, InFlight, now);
    }

    // False when it covers a number never sent, which no honest peer can have received.
    public bool OnAck(
        AckRanges ranges,
        long delay,
        long now,
        out AckNews news,
        bool endsSilence = false
    )
    {
        news = default;
        var largest = ranges.Largest;
        if (largest >= NextNumber)
            return false;
        var newest = largest >= oldest ? At(largest) : default;
        var hasSettled = false;
        var heard = Heard.Nothing;
        acknowledgedCount = lostCount = 0;
        while (ranges.TryNext(out var range))
            for (var number = range.End - 1; number >= Math.Max(range.Start, oldest); number--)
            {
                Walked++;
                ref var record = ref At(number);
                if (record.State == PacketState.Skipped)
                    return false;
                hasSettled |= Settle(number, ref record, ref heard);
            }
        LargestAcknowledged = Math.Max(LargestAcknowledged, largest);
        if (heard == Heard.Nothing)
            return true;
        timeouts = ProbesDue = 0;
        if (endsSilence)
            RoundTrip.OnSilenceOver(order);
        var isSampled =
            hasSettled
            && newest.Epoch == epoch
            && newest.State is not (PacketState.Settled or PacketState.Probing)
            && RoundTrip.TryAdd(newest.Order, Math.Max(1, now - newest.SentAt), delay, now);
        news = new AckNews(heard, isSampled);
        FindLost(now);
        Rearm();
        if (acknowledgedCount == 0)
            return true;
        var settled = acknowledged.AsSpan(0, acknowledgedCount);
        settled.Reverse();
        speed.OnAcknowledged(settled, RoundTrip, isSampled, now);
        return true;
    }

    // Once what armed the timeout has arrived, a ping sent after it is what is waited for.
    void Rearm()
    {
        if (eliciting == 0 || (armedBy >= oldest && At(armedBy).State == PacketState.InFlight))
            return;
        for (
            var number = Math.Max(oldest, LargestAcknowledged + 1);
            number < NextNumber;
            number++, Walked++
        )
        {
            ref var record = ref At(number);
            if (record.State != PacketState.InFlight)
                continue;
            (lastElicitingAt, armedBy) = (record.SentAt, number);
            return;
        }
    }

    public void OnFirstPath(long roundTrip) => RoundTrip.Restart(roundTrip);

    // Nothing sent on the old path counts any more, and its data goes out again at once on the new one.
    public void Move(PathMove move, long now)
    {
        for (var number = oldest; number < NextNumber; number++)
        {
            ref var record = ref At(number);
            if (record.State != PacketState.InFlight)
                continue;
            record.State = PacketState.Left;
            record.LostAt = now;
            Land(record);
            outcomes.OnLost(record.Content);
        }
        epoch++;
        timeouts = ProbesDue = 0;
        lossAt = narrowSince = Micros.Never;
        narrowSize = 0;
        HasFullSizeArrived = false;
        if (move.KeepsEstimates)
            return;
        RoundTrip.Restart(move.FirstRoundTrip);
        speed.Reset(RoundTrip, now);
    }

    // It may remember over a megabyte, and what is left of a closed session may stay for a day.
    public void LetGo()
    {
        records = [];
        acknowledged = lost = [];
    }

    // Once the network is said to have changed, an ack of what went out before says nothing of now.
    public void DistrustPath() => heardFrom = order;

    public void OnPaused(bool runsRarely) => RoundTrip.OnPaused(order, runsRarely);

    public void OnDeadline(long now)
    {
        if (Deadline > now)
            return;
        if (lossAt <= now)
        {
            lostCount = 0;
            FindLost(now);
            return;
        }
        ProbesDue = ProbesPerTimeout;
        timeouts++;
    }

    bool Settle(long number, ref Record record, ref Heard heard)
    {
        var was = record.State;
        record.State = PacketState.Settled;
        switch (was)
        {
            case PacketState.InFlight:
                Land(record);
                Push(ref acknowledged, ref acknowledgedCount, number, record);
                break;
            case PacketState.Lost:
                WronglyLost++;
                if (record.Epoch == epoch)
                    speed.OnFound(number);
                break;
            case PacketState.Probing:
                outcomes.OnAcknowledged(record.Content);
                return false;
            case PacketState.Settled:
                return false;
        }
        answeredBelow = Math.Max(answeredBelow, number + 1);
        AnsweredAt = Math.Max(AnsweredAt, record.SentAt);
        if (heard == Heard.Nothing)
            heard = Heard.Elsewhere;
        if (record.Epoch == epoch)
        {
            largestOrder = Math.Max(largestOrder, record.Order);
            if (record.Order >= heardFrom)
                heard = Heard.OnPath;
            if (was != PacketState.AckOnly && record.Size >= narrowSize)
            {
                HasFullSizeArrived |= record.Size == ShortPacket.Datagram;
                narrowSince = Micros.Never;
                narrowSize = 0;
            }
        }
        outcomes.OnAcknowledged(record.Content);
        return was != PacketState.AckOnly;
    }

    void FindLost(long now)
    {
        lossAt = Micros.Never;
        var delay = RoundTrip.LossDelay;
        Walked += Math.Max(0, LargestAcknowledged - oldest);
        for (var number = oldest; number < LargestAcknowledged; number++)
        {
            ref var record = ref At(number);
            if (record.State != PacketState.InFlight)
                continue;
            if (record.SentAt + delay > now && largestOrder - record.Order < PacketThreshold)
            {
                lossAt = Math.Min(lossAt, record.SentAt + delay);
                continue;
            }
            record.State = PacketState.Lost;
            record.LostAt = now;
            Land(record);
            Push(ref lost, ref lostCount, number, record);
            outcomes.OnLost(record.Content);
            if (record.Epoch != epoch)
                continue;
            narrowSince = Math.Min(narrowSince, record.SentAt);
            narrowSize = Math.Max(narrowSize, record.Size);
        }
        // Small packets may go on arriving where larger ones no longer fit: filled up, they show it.
        var limit = Math.Max(
            NetTiming.SilentAfter(RoundTrip.Smoothed),
            NarrowRoundTrips * RoundTrip.Smoothed
        );
        if (now - narrowSince >= limit)
            HasFullSizeArrived = false;
        if (lostCount == 0)
            return;
        Lost += lostCount;
        var packets = lost.AsSpan(0, lostCount);
        speed.OnLost(packets, IsPersistent(packets), now);
    }

    // Everything lost for three timeouts on end, with nothing sent meanwhile acknowledged.
    bool IsPersistent(ReadOnlySpan<SettledPacket> packets)
    {
        var limit = PersistentTimeouts * RoundTrip.Timeout;
        var from = -1;
        for (var i = 0; i < packets.Length; i++)
        {
            if (packets[i].SentAt <= RoundTrip.MeasuredAt)
                continue;
            if (from < 0 || HasArrived(packets[i - 1].Number, packets[i].Number))
                from = i;
            if (packets[i].SentAt - packets[from].SentAt > limit)
                return true;
        }
        return false;
    }

    bool HasArrived(long after, long before)
    {
        for (var number = after + 1; number < before; number++)
            if (At(number).State == PacketState.Settled)
                return true;
        return false;
    }

    void Land(in Record record)
    {
        eliciting--;
        InFlight -= record.Size;
    }

    // A lost packet stays a while, so that an ack still on its way can show the loss was none.
    void Forget(long now)
    {
        var keep = PersistentTimeouts * RoundTrip.Timeout;
        while (oldest < NextNumber)
        {
            ref var record = ref At(oldest);
            var isNeeded = record.State switch
            {
                PacketState.InFlight => true,
                PacketState.Lost or PacketState.Left => now - record.LostAt <= keep
                    && NextNumber - oldest < LostKept,
                PacketState.Skipped => oldest > LargestAcknowledged
                    && NextNumber - oldest < SkippedKept,
                PacketState.AckOnly or PacketState.Probing => oldest > LargestAcknowledged
                    && NextNumber - oldest < AckOnlyKept,
                _ => false,
            };
            if (isNeeded)
                return;
            oldest++;
        }
    }

    ref Record At(long number) => ref records[(int)(number & (records.Length - 1))];

    void Grow()
    {
        var grown = new Record[records.Length * 2];
        for (var number = oldest; number < NextNumber; number++)
            grown[number & (grown.Length - 1)] = At(number);
        records = grown;
    }

    static void Push(ref SettledPacket[] packets, ref int count, long number, in Record record)
    {
        if (count == packets.Length)
            Array.Resize(ref packets, count * 2);
        packets[count++] = new SettledPacket(number, record.SentAt, record.Size);
    }

    static int DrawSkip(EntropySource entropy)
    {
        Span<byte> drawn = stackalloc byte[sizeof(ushort)];
        entropy(drawn);
        return BinaryPrimitives.ReadUInt16LittleEndian(drawn) % SkipWithin;
    }
}
