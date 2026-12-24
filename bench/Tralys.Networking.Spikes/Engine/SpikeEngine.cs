using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Tralys.Networking.Spikes.Engine;

sealed class SpikeEngine
{
    public const int Datagram = 1200;
    public const int Header = 1 + 8 + 4;
    public const int Tag = 16;

    const long AckDelay = 25 * Clock.Millisecond;
    const long InitialRoundTrip = 333 * Clock.Millisecond;
    const long PingEvery = Clock.Second;
    const int PacketThreshold = 3;
    const int Probes = 2;
    const int MaxAckRanges = 32;
    const int MaxPieces = 6;

    enum State : byte
    {
        Free,
        AckOnly,
        InFlight,
        Lost,
        Done,
    }

    record struct Piece(long Start, long End);

    [InlineArray(MaxPieces)]
    struct Pieces
    {
        Piece first;
    }

    struct Sent
    {
        public long Number;
        public long Order;
        public long ElicitingOrder;
        public long Time;
        public long LostAt;
        public long AckLargest;
        public int Size;
        public int PieceCount;
        public State State;
        public bool Counted;
        public Pieces Pieces;
    }

    readonly ulong id;
    readonly SendRing ring;
    readonly Controller controller;
    readonly Sent[] sent;
    readonly RangeSet acknowledged = new();
    readonly RangeSet lost = new();
    readonly RangeSet numbers = new();
    readonly RangeSet pending = new();
    Settled[] settled = new Settled[64];

    long nextNumber;
    long oldest;
    long order;
    long elicitingOrder;
    long sentTo;
    long flushedTo;
    long unacknowledged;
    int flights;
    long largestAcked = -1;
    long largestAckedOrder = -1;
    long lossAt = Clock.Never;
    long lastEliciting;
    long firstSampleAt = Clock.Never;
    int probesDue;
    int timeouts;
    long paceAt = -Clock.Never;
    bool pingDue;

    long floor;
    long largestReceived = -1;
    long largestReceivedAt;
    long largestEliciting = -1;
    int unansweredPackets;
    long ackAt = Clock.Never;
    bool ackDue;

    public SpikeEngine(ulong id, Controller controller, int bufferBytes, int records, long now)
    {
        this.id = id;
        this.controller = controller;
        ring = new SendRing(bufferBytes);
        sent = new Sent[records];
        lastEliciting = now;
        controller.Reset(now);
    }

    public SendRing Ring => ring;
    public long SmoothedRoundTrip { get; private set; } = InitialRoundTrip;
    public long RoundTripVariation { get; private set; } = InitialRoundTrip / 2;
    public long LatestRoundTrip { get; private set; }
    public long LowestRoundTrip { get; private set; }

    public long AdjustedRoundTrip { get; private set; }

    public long InFlight { get; private set; }
    public long Unsent => flushedTo - sentTo;
    public long QueuedAgain => lost.Total;
    public bool HasData => lost.Count > 0 || sentTo < flushedTo;
    public long Received { get; private set; }

    public long PacketsSent { get; private set; }
    public long PacketsLost { get; private set; }
    public long SpuriousLosses { get; private set; }
    public long Collapses { get; private set; }

    bool WindowOpen => InFlight + Datagram <= controller.Window;
    long Timeout =>
        SmoothedRoundTrip + Math.Max(4 * RoundTripVariation, Clock.Millisecond) + AckDelay;

    public void Flush() => flushedTo = ring.Published;

    public long Deadline(long now)
    {
        var at = Math.Min(Math.Min(lastEliciting + PingEvery, ackAt), lossAt);
        if (lossAt == Clock.Never && flights > 0)
            at = Math.Min(at, lastEliciting + (Timeout << Math.Min(timeouts, 12)));
        if (paceAt > now && HasData && WindowOpen)
            at = Math.Min(at, paceAt);
        return at;
    }

    public void OnDeadline(long now)
    {
        if (lossAt <= now)
        {
            DetectLost(now);
        }
        else if (
            lossAt == Clock.Never
            && flights > 0
            && lastEliciting + (Timeout << Math.Min(timeouts, 12)) <= now
        )
        {
            probesDue = Probes;
            timeouts++;
        }
        if (lastEliciting + PingEvery <= now)
        {
            if (flights > 0)
                probesDue = Probes;
            else
                pingDue = true;
        }
    }

    public void Move(long now)
    {
        for (var number = oldest; number < nextNumber; number++)
        {
            ref var record = ref At(number);
            if (record.Number != number)
                continue;
            if (record.State == State.InFlight)
                Requeue(ref record, now);
            record.Counted = false;
        }
        lossAt = Clock.Never;
        probesDue = timeouts = 0;
        firstSampleAt = Clock.Never;
        LatestRoundTrip = 0;
        SmoothedRoundTrip = InitialRoundTrip;
        RoundTripVariation = InitialRoundTrip / 2;
        controller.Reset(now);
        paceAt = -Clock.Never;
        pingDue = true;
    }

    public void OnPacket(long now, ReadOnlySpan<byte> packet)
    {
        long number = BinaryPrimitives.ReadUInt32BigEndian(packet[9..]);
        if (number < floor || numbers.Contains(number))
            return;
        var eliciting = false;
        var at = Header;
        while (at < packet.Length)
        {
            var type = packet[at++];
            switch (type)
            {
                case 0x00:
                    break;
                case 0x01:
                    eliciting = true;
                    break;
                case 0x02:
                    OnAck(now, packet, ref at);
                    break;
                case 0x0e:
                    eliciting = true;
                    Wire.Get(packet, ref at);
                    var offset = Wire.Get(packet, ref at);
                    var length = (int)Wire.Get(packet, ref at);
                    OnStream(offset, packet.Slice(at, length));
                    at += length;
                    break;
                default:
                    throw new InvalidDataException($"frame type {type:x2}");
            }
        }
        Note(now, number, eliciting);
    }

    void Note(long now, long number, bool eliciting)
    {
        numbers.Add(number, number + 1);
        if (numbers.Count > MaxAckRanges)
            Forget(numbers.End(0) - 1);
        var gap = number > largestReceived + 1;
        if (number > largestReceived)
        {
            largestReceived = number;
            largestReceivedAt = now;
        }
        if (!eliciting)
            return;
        unansweredPackets++;
        if (number < largestEliciting || (gap && largestEliciting >= 0) || unansweredPackets >= 2)
            ackDue = true;
        else if (ackAt == Clock.Never)
            ackAt = now + AckDelay;
        largestEliciting = Math.Max(largestEliciting, number);
    }

    void Forget(long upTo)
    {
        floor = Math.Max(floor, upTo + 1);
        numbers.Remove(0, floor);
    }

    void OnStream(long offset, ReadOnlySpan<byte> data)
    {
        if (!data.SequenceEqual(Pattern.At(offset, data.Length)))
            throw new InvalidDataException($"wrong bytes at offset {offset}");
        var end = offset + data.Length;
        if (end <= Received)
            return;
        if (offset > Received)
        {
            pending.Add(offset, end);
            return;
        }
        Received = end;
        if (pending.Count == 0)
            return;
        if (pending.Start(0) <= Received)
            Received = Math.Max(Received, pending.End(0));
        pending.Remove(0, Received);
        while (pending.Count > 0 && pending.Start(0) <= Received)
        {
            Received = Math.Max(Received, pending.End(0));
            pending.Remove(0, Received);
        }
    }

    void OnAck(long now, ReadOnlySpan<byte> packet, ref int at)
    {
        var largest = Wire.Get(packet, ref at);
        var delay = Wire.Get(packet, ref at) << 3;
        var more = Wire.Get(packet, ref at);
        var high = largest;
        var low = high - Wire.Get(packet, ref at);
        if (largest >= nextNumber)
            throw new InvalidDataException("ack for a packet never sent");

        ref var newest = ref At(largest);
        var newestKnown = newest.Number == largest;
        var newestState = newestKnown ? newest.State : State.Free;
        var newestTime = newest.Time;
        var samePath = newestKnown && newest.Counted;
        var newestOrder = newest.Order;

        var count = 0;
        var any = false;
        while (true)
        {
            for (var number = high; number >= Math.Max(low, oldest); number--)
            {
                ref var record = ref At(number);
                if (record.Number != number || record.State is State.Free or State.Done)
                    continue;
                any |= Settle(ref record, ref count);
            }
            if (more-- == 0)
                break;
            high = low - Wire.Get(packet, ref at) - 2;
            low = high - Wire.Get(packet, ref at);
        }
        var acked = settled.AsSpan(0, count);
        acked.Reverse();

        largestAcked = Math.Max(largestAcked, largest);
        if (newestState == State.AckOnly && newestOrder > largestAckedOrder)
        {
            largestAckedOrder = newestOrder;
            if (!any && flights > 0)
                DetectLost(now);
        }
        if (!any)
            return;

        unacknowledged = acknowledged.FirstMissing(
            unacknowledged,
            sentTo,
            out var firstMissing,
            out _
        )
            ? firstMissing
            : sentTo;
        acknowledged.Remove(0, unacknowledged);
        lost.Remove(0, unacknowledged);
        ring.Release(unacknowledged);
        timeouts = probesDue = 0;

        var roundTrip = 0L;
        if (
            samePath
            && (
                newestState is State.InFlight or State.Lost
                || (newestState == State.AckOnly && count > 0)
            )
        )
        {
            roundTrip = Math.Max(1, now - newestTime);
            UpdateRoundTrip(now, roundTrip, delay);
        }
        if (count > 0)
            largestAckedOrder = Math.Max(largestAckedOrder, orderOfNewest);
        DetectLost(now, count);
        if (count > 0)
            controller.OnAck(this, settled.AsSpan(0, count), roundTrip, now);
    }

    long orderOfNewest;

    bool Settle(ref Sent record, ref int count)
    {
        var was = record.State;
        record.State = State.Done;
        if (was == State.AckOnly)
            return false;
        if (was == State.InFlight)
        {
            flights--;
            if (record.Counted)
            {
                InFlight -= record.Size;
                if (count == 0)
                    orderOfNewest = record.Order;
                Push(ref count, record);
            }
        }
        else
        {
            SpuriousLosses++;
            controller.OnFound(record.ElicitingOrder);
        }
        for (var i = 0; i < record.PieceCount; i++)
        {
            var piece = record.Pieces[i];
            lost.Remove(piece.Start, piece.End);
            if (piece.End > unacknowledged)
                acknowledged.Add(Math.Max(piece.Start, unacknowledged), piece.End);
        }
        if (record.AckLargest >= 0)
            Forget(record.AckLargest);
        return true;
    }

    void Push(ref int count, in Sent record)
    {
        if (count == settled.Length)
            Array.Resize(ref settled, count * 2);
        settled[count++] = new Settled(
            record.Number,
            record.ElicitingOrder,
            record.Time,
            record.Size
        );
    }

    void UpdateRoundTrip(long now, long sample, long delay)
    {
        delay = Math.Min(delay, AckDelay);
        LatestRoundTrip = sample;
        AdjustedRoundTrip = Math.Max(1, sample - delay);
        if (firstSampleAt == Clock.Never)
        {
            firstSampleAt = now;
            LowestRoundTrip = SmoothedRoundTrip = sample;
            RoundTripVariation = sample / 2;
            return;
        }
        LowestRoundTrip = Math.Min(LowestRoundTrip, sample);
        var adjusted = sample >= LowestRoundTrip + delay ? sample - delay : sample;
        RoundTripVariation =
            ((3 * RoundTripVariation) + Math.Abs(SmoothedRoundTrip - adjusted)) / 4;
        SmoothedRoundTrip = ((7 * SmoothedRoundTrip) + adjusted) / 8;
    }

    // The first `kept` entries of `settled` are acks the caller still has to report.
    void DetectLost(long now, int kept = 0)
    {
        lossAt = Clock.Never;
        var delay = Math.Max(
            9 * Math.Max(LatestRoundTrip, SmoothedRoundTrip) / 8,
            Clock.Millisecond
        );
        var keep = 3 * Timeout;
        var count = kept;
        var first = -1L;
        for (var number = oldest; number < nextNumber; number++)
        {
            ref var record = ref At(number);
            if (record.Number != number)
                continue;
            if (record.State == State.Lost)
            {
                if (now - record.LostAt > keep)
                    record.State = State.Done;
                else if (first < 0)
                    first = number;
                continue;
            }
            if (record.State != State.InFlight)
                continue;
            if (first < 0)
                first = number;
            if (number > largestAcked)
                break;
            if (record.Time + delay <= now || largestAckedOrder - record.Order >= PacketThreshold)
            {
                Requeue(ref record, now);
                PacketsLost++;
                if (record.Counted)
                    Push(ref count, record);
            }
            else
            {
                lossAt = Math.Min(lossAt, record.Time + delay);
            }
        }
        oldest = first < 0 ? nextNumber : first;
        if (count == kept)
            return;
        var losses = settled.AsSpan(kept, count - kept);
        controller.OnLost(this, losses, IsPersistent(losses), now);
    }

    void Requeue(ref Sent record, long now)
    {
        record.State = State.Lost;
        record.LostAt = now;
        flights--;
        if (record.Counted)
            InFlight -= record.Size;
        for (var i = 0; i < record.PieceCount; i++)
        {
            var piece = record.Pieces[i];
            var from = Math.Max(piece.Start, unacknowledged);
            while (
                from < piece.End
                && acknowledged.FirstMissing(from, piece.End, out var start, out var end)
            )
            {
                lost.Add(start, end);
                from = end;
            }
        }
    }

    bool IsPersistent(ReadOnlySpan<Settled> losses)
    {
        var limit = 3 * Timeout;
        var run = default(Settled);
        var previous = default(Settled);
        var started = false;
        foreach (var loss in losses)
        {
            if (loss.Time <= firstSampleAt)
                continue;
            if (!started || !Unbroken(previous.Number, loss.Number))
                run = loss;
            started = true;
            if (loss.Time - run.Time > limit)
            {
                Collapses++;
                return true;
            }
            previous = loss;
        }
        return false;
    }

    bool Unbroken(long from, long to)
    {
        for (var number = from + 1; number < to; number++)
        {
            ref var record = ref At(number);
            if (record.Number == number && record is { State: State.Done, ElicitingOrder: >= 0 })
                return false;
        }
        return true;
    }

    public int Write(long now, Span<byte> packet)
    {
        var probe = probesDue > 0;
        var send = HasData && WindowOpen && paceAt <= now;
        var ack = (ackDue || ackAt <= now) && numbers.Count > 0;
        if (!(ack || probe || send || pingDue))
            return 0;

        var number = nextNumber;
        ref var record = ref At(number);
        if (record.State == State.InFlight)
            throw new InvalidOperationException("the record ring is too small");
        nextNumber++;
        record.Number = number;
        record.Time = now;
        record.Order = order++;
        record.AckLargest = -1;
        record.PieceCount = 0;
        record.Counted = true;

        packet[0] = 0x43;
        BinaryPrimitives.WriteUInt64BigEndian(packet[1..], id);
        BinaryPrimitives.WriteUInt32BigEndian(packet[9..], (uint)number);
        var at = Header;
        if (numbers.Count > 0 && (ack || unansweredPackets > 0))
        {
            at = PutAck(now, packet, at);
            record.AckLargest = largestReceived;
        }
        if (send || probe)
            at = PutStream(packet, at, ref record, send, probe);
        var eliciting = record.PieceCount > 0;
        if ((probe || pingDue) && !eliciting)
        {
            packet[at++] = 0x01;
            eliciting = true;
        }
        if (probe)
            probesDue--;

        var size = at + Tag;
        record.Size = size;
        PacketsSent++;
        if (!eliciting)
        {
            record.State = State.AckOnly;
            record.ElicitingOrder = -1;
            return size;
        }
        pingDue = false;
        record.State = State.InFlight;
        record.ElicitingOrder = elicitingOrder++;
        flights++;
        InFlight += size;
        lastEliciting = now;
        controller.OnSent(this, record.ElicitingOrder, now);
        if (controller.Rate is > 0 and var rate)
            paceAt =
                Math.Max(paceAt, now - (controller.Burst * Clock.Second / rate))
                + (size * Clock.Second / rate);
        return size;
    }

    int PutAck(long now, Span<byte> packet, int at)
    {
        var last = numbers.Count - 1;
        packet[at++] = 0x02;
        at = Wire.Put(packet, at, numbers.End(last) - 1);
        at = Wire.Put(packet, at, Math.Max(0, now - largestReceivedAt) >> 3);
        at = Wire.Put(packet, at, last);
        at = Wire.Put(packet, at, numbers.End(last) - 1 - numbers.Start(last));
        for (var i = last - 1; i >= 0; i--)
        {
            at = Wire.Put(packet, at, numbers.Start(i + 1) - numbers.End(i) - 1);
            at = Wire.Put(packet, at, numbers.End(i) - 1 - numbers.Start(i));
        }
        ackDue = false;
        ackAt = Clock.Never;
        unansweredPackets = 0;
        return at;
    }

    int PutStream(Span<byte> packet, int at, ref Sent record, bool send, bool probe)
    {
        const int limit = Datagram - Tag;
        if (probe && (lost.Count == 0 || (lost.Start(0) > unacknowledged && probesDue == Probes)))
        {
            var from = unacknowledged;
            var to = Math.Min(sentTo, unacknowledged + limit - at);
            while (from < to && acknowledged.FirstMissing(from, to, out var start, out var end))
            {
                if (!PutPiece(packet, ref at, ref record, start, ref end))
                    break;
                from = end;
            }
        }
        while (lost.Count > 0)
        {
            var (start, end) = (lost.Start(0), lost.End(0));
            if (!PutPiece(packet, ref at, ref record, start, ref end))
                break;
            lost.Remove(start, end);
        }
        if (sentTo < flushedTo && (send || record.PieceCount == 0))
        {
            var end = flushedTo;
            if (PutPiece(packet, ref at, ref record, sentTo, ref end))
                sentTo = end;
        }
        return at;
    }

    bool PutPiece(Span<byte> packet, ref int at, ref Sent record, long start, ref long end)
    {
        var head = 4 + Wire.Size(start);
        var room = Datagram - Tag - at - head;
        if (room <= 0 || record.PieceCount == MaxPieces)
            return false;
        var length = (int)Math.Min(end - start, room);
        end = start + length;
        packet[at++] = 0x0e;
        packet[at++] = 0;
        at = Wire.Put(packet, at, start);
        Wire.PutShort(packet, at, length);
        at += 2;
        ring.CopyTo(start, packet.Slice(at, length));
        at += length;
        record.Pieces[record.PieceCount++] = new Piece(start, end);
        return true;
    }

    ref Sent At(long number) => ref sent[number & (sent.Length - 1)];
}
