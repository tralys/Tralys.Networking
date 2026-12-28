using Tralys.Networking.Boundary;
using Tralys.Networking.Engine;
using Tralys.Networking.Packets;
using Tralys.Networking.Speed;

namespace Tralys.Networking.Records;

// One session on a link that delivers in order by itself: QMux records on TLS or a WebSocket.
[FramePath]
internal sealed class RecordCore : SessionEngine
{
    public const int LargestWrite = 16_384;
    const int LargestRecord = TransportParameters.LeastRecord;
    const int MostAhead = 40;
    const int PingsKept = 40;

    const long MostUnproven = 128 * 1_024;
    const long ProveEvery = 16 * 1_024;
    const long PingEvery = Micros.Second;

    // Many a proxy closes a link that has carried nothing for a minute.
    const long LongestQuiet = 30 * Micros.Second;
    const long LeastCarried = 16 * 1_024;
    const long QuietFor = Micros.Second;
    const int SilentRoundTrips = 4;
    const long LingersQuiet = 10 * Micros.Second;
    const long LingersFor = 30 * Micros.Second;

    readonly int window;
    readonly long givesUpAfter;

    readonly byte[] size = new byte[Varint.MaxSize];
    readonly byte[] record = new byte[LargestRecord];
    int sizeFilled;
    int recordLength = -1;
    int recordFilled;

    readonly Queue<Ping> pings = new(PingsKept);
    long pingsSent;
    long pingedAt = -Micros.Never;
    long pingedPosition;
    double bytesPerMicrosecond;
    long lastAsked = -1;
    long owedAnswer = -1;

    long heardAt;
    long endedAt;
    bool isSilent;
    bool hasSaidParameters;
    bool hasHeardParameters;
    bool isWriting;
    bool isBroken;
    bool hasPeerEnded;

    readonly record struct Ping(long Number, long Position, long SentAt, long ConfirmedThen);

    public RecordCore(SessionSetup setup)
        : base(setup, peerWindow: 0)
    {
        window = setup.Limits.Window;
        givesUpAfter = NetTiming.GivesUpAfter(IsServer, setup.SilenceLimit);
        heardAt = setup.Now;
        Link.History.Note(Decision.UpOnLink);
        Link.MarkUp();
    }

    public RoundTrip RoundTrip { get; } = new();

    public long RestsUntil(long now) => Budget.RestsUntil(now);

    // Nothing more will be written, so the link's sending side can end.
    public bool HasSaidAll => IsEnding && !isWriting && (IsOver || isBroken);

    // Whoever closes waits for the other to end too, or what is still on its way could be lost.
    public bool IsFinished(long now) =>
        IsEnding && ((hasPeerEnded && HasSaidAll) || now >= LingerEndsAt);

    long LingerEndsAt => Math.Min(Math.Max(heardAt, endedAt) + LingersQuiet, endedAt + LingersFor);

    long SilentFrom => heardAt + QuietFor;

    long GivesUpAt => Math.Min(SilentFrom + givesUpAfter, SleepEndsAt(isSilent));

    long SilentAt => SilentFrom + NetTiming.SilentAfter(RoundTrip.Lowest, SilentRoundTrips);

    long PingAt =>
        pingedAt + Math.Min(LongestQuiet, NetTiming.RepeatsAfter(PingEvery, pingedAt - SilentFrom));

    public override long Deadline(long now)
    {
        var rests = RestsUntil(now) is var until && until > now ? until : Micros.Never;
        if (IsEnding)
            return Math.Min(
                rests,
                Link.IsDown ? Math.Max(endedAt, LingerEndsAt) : TellsDownAt(now)
            );
        var at = Math.Min(Math.Min(GivesUpAt, DrainEndsAt), rests);
        at = Math.Min(at, Sending.Lag.Deadline);
        if (!isSilent)
            at = Math.Min(at, SilentAt);
        return isWriting || isBroken ? at : Math.Min(at, PingAt);
    }

    // Later than that only a full ring keeps Down back, and the loop rings once it has room.
    long TellsDownAt(long now) =>
        Math.Min(DrainEndsAt, LingerEndsAt) is var at && at > now ? at : Micros.Never;

    public override void OnDeadline(long now)
    {
        if (IsEnding)
            return;
        if (now >= GivesUpAt)
        {
            Close(CloseWord.Abort(CloseCode.SilentTooLong, DownCause.Timeout), now);
            return;
        }
        if (!isSilent && now >= SilentAt)
        {
            isSilent = true;
            Link.SetSilent(true);
        }
        JudgeLag(isSilent, now);
        Look(now);
    }

    public void OnBytes(scoped ReadOnlySpan<byte> bytes, long now)
    {
        heardAt = now;
        BytesReceived += bytes.Length;
        if (isSilent && !IsEnding)
        {
            isSilent = false;
            RoundTrip.OnSilenceOver(pingsSent);
            Link.SetSilent(false);
            JudgeLag(isSilent, now);
        }
        while (!bytes.IsEmpty && !IsEnding)
        {
            if (recordLength < 0 && !TryReadSize(ref bytes, now))
                return;
            if (recordFilled == 0 && bytes.Length >= recordLength)
            {
                var whole = bytes[..recordLength];
                bytes = bytes[recordLength..];
                Read(whole, now);
            }
            else
            {
                var taken = Math.Min(bytes.Length, recordLength - recordFilled);
                bytes[..taken].CopyTo(record.AsSpan(recordFilled));
                bytes = bytes[taken..];
                recordFilled += taken;
                if (recordFilled < recordLength)
                    break;
                Read(record.AsSpan(0, recordLength), now);
            }
            recordFilled = sizeFilled = 0;
            recordLength = -1;
        }
        Deliver(now);
    }

    // The peer ended the link. Without a close before it, nobody knows why.
    public void OnPeerEnded(long now)
    {
        hasPeerEnded = true;
        if (IsEnding)
            return;
        OnHeardEnd(CloseWord.Abort(0, DownCause.Lost), now);
        Deliver(now);
    }

    void OnHeardEnd(CloseWord word, long now)
    {
        if (TryEnd(SessionEnding.Heard, word))
            endedAt = now;
    }

    public void OnWritten() => isWriting = false;

    // Only our side is lost: what the peer still says decides how the session ended.
    public void OnWriteFailed()
    {
        isWriting = false;
        isBroken = true;
    }

    // After a drain, whoever hears Down may let go of everything: and what the link still carries would be lost with it, unless the peer has ended too.
    protected override void TellDown(long now)
    {
        var isWaiting = !Why.IsAbort && !Link.Close.IsAbort;
        if (!isWaiting || hasPeerEnded || now >= Math.Min(DrainEndsAt, LingerEndsAt))
            Link.MarkDown(Why);
    }

    // One record of what is due, or nothing. The next one waits until the link has taken this one.
    public int Write(Span<byte> target, long now)
    {
        if (isWriting || isBroken)
            return 0;
        Look(now);
        var writer = new FrameWriter(target[Varint.TwoBytes..LargestWrite]);
        if (!hasSaidParameters)
        {
            hasSaidParameters = true;
            TransportParameters.Write(ref writer, IsServer, window);
        }
        if (Ending == SessionEnding.Owed)
        {
            writer.PutClose(Why.Code);
            Ending = SessionEnding.Said;
        }
        else if (!IsEnding)
        {
            PutFrames(ref writer, now);
        }
        if (writer.At == 0)
            return 0;
        isWriting = true;
        BytesSent += Varint.TwoBytes + writer.At;
        Varint.WriteTwoBytes(target, writer.At);
        return Varint.TwoBytes + writer.At;
    }

    void PutFrames(ref FrameWriter writer, long now)
    {
        if (owedAnswer >= 0)
        {
            writer.Put(QmuxFrameType.PingAnswer);
            writer.Put(owedAnswer);
            owedAnswer = -1;
        }
        TryPutLimit(ref writer, out _);
        PutStream(ref writer);
        if (hasHeardParameters)
            TryPutBlocked(ref writer, out _);
        if (IsPingDue(now))
        {
            writer.Put(QmuxFrameType.Ping);
            writer.Put(pingsSent);
            // The newest one's answer proves all that the oldest one's would.
            if (pings.Count == PingsKept)
                pings.Dequeue();
            pings.Enqueue(new Ping(pingsSent++, Sending.Sent, now, Sending.Confirmed));
            pingedAt = now;
            pingedPosition = Sending.Sent;
        }
    }

    void PutStream(ref FrameWriter writer)
    {
        if (!Sending.TryPeek(out var next))
            return;
        var room = writer.Room - MostAhead;
        var most = Math.Min(room, Sending.Confirmed + MostUnproven - next.Start);
        if (most <= 0)
            return;
        var part = next with { End = next.Start + Math.Min(next.Length, most) };
        PutStreamHead(ref writer, part.Start);
        writer.Put(part.Length);
        Sending.CopyTo(part, writer.Take((int)part.Length));
        Sending.MarkSent(part);
        TellSent(Sending.Confirmed);
    }

    // Whatever is sent is proven within a round trip or two: with none on its way, a ping goes along at once.
    bool IsPingDue(long now)
    {
        var unasked = Sending.Sent - pingedPosition;
        return now >= PingAt || unasked >= ProveEvery || (unasked > 0 && pings.Count == 0);
    }

    // As often as the session is served: a close must not wait for a write that never ends.
    public void Look(long now)
    {
        LookAtLink(now);
        CloseOnceDue(hasDelivered: Sending.Sent == Link.End, now);
    }

    bool TryReadSize(ref ReadOnlySpan<byte> bytes, long now)
    {
        while (!bytes.IsEmpty)
        {
            size[sizeFilled++] = bytes[0];
            bytes = bytes[1..];
            if (!Varint.TryRead(size.AsSpan(0, sizeFilled), out var length, out _))
                continue;
            if (length is > 0 and <= LargestRecord)
            {
                recordLength = (int)length;
                return true;
            }
            Fail(length == 0 ? CloseCode.ProtocolViolation : CloseCode.FrameEncoding, now);
            return false;
        }
        return false;
    }

    void Read(ReadOnlySpan<byte> frames, long now)
    {
        var reader = new FrameReader(frames);
        while (reader.Left > 0 && !IsEnding)
        {
            var before = reader.Left;
            if (!reader.TryRead(out var type))
            {
                Fail(CloseCode.FrameEncoding, now);
                return;
            }
            if (before - reader.Left > Varint.Size(type))
            {
                Fail(CloseCode.ProtocolViolation, now);
                return;
            }
            if (ReadFrame(type, ref reader, now) is { } error)
            {
                Fail(error, now);
                return;
            }
        }
    }

    CloseCode? ReadFrame(long type, ref FrameReader reader, long now)
    {
        if (type == QmuxFrameType.TransportParameters)
            return ReadParameters(ref reader);
        if (!hasHeardParameters)
            return CloseCode.ProtocolViolation;
        switch (type)
        {
            case FrameType.Padding:
                reader.SkipPadding();
                return null;
            case >= FrameType.Stream and <= (FrameType.Stream | 0x07):
                return ReadStream(type, ref reader, mayLeaveGaps: false, out _);
            case FrameType.MaxData
            or FrameType.DataBlocked
            or FrameType.MaxStreamData
            or FrameType.StreamDataBlocked:
                return ReadLimit(type, ref reader);
            case FrameType.CloseTransport or FrameType.CloseApplication:
                if (!reader.TryReadClose(type == FrameType.CloseTransport, out var said))
                    return CloseCode.FrameEncoding;
                OnHeardEnd(CloseWord.FromPeer(said), now);
                return null;
            case QmuxFrameType.Ping:
                return ReadPing(ref reader);
            case QmuxFrameType.PingAnswer:
                return ReadAnswer(ref reader, now);
            // Streams never end or reset here, and there is only one.
            case 0x04 or 0x05 or 0x12 or 0x13 or 0x16 or 0x17:
                return CloseCode.ProtocolViolation;
            default:
                return CloseCode.FrameEncoding;
        }
    }

    CloseCode? ReadParameters(ref FrameReader reader)
    {
        if (hasHeardParameters)
            return CloseCode.ProtocolViolation;
        hasHeardParameters = true;
        var error = TransportParameters.Read(ref reader, IsServer, out var peerWindow);
        Sending.OnLimit(peerWindow);
        return error;
    }

    CloseCode? ReadPing(ref FrameReader reader)
    {
        if (!reader.TryRead(out var number))
            return CloseCode.FrameEncoding;
        if (number <= lastAsked)
            return CloseCode.ProtocolViolation;
        lastAsked = owedAnswer = number;
        return null;
    }

    public override void OnResumed(bool runsRarely) => RoundTrip.OnPaused(pingsSent, runsRarely);

    public override void WriteGauges() => WriteGauges(RoundTrip, isOnUdp: false);

    CloseCode? ReadAnswer(ref FrameReader reader, long now)
    {
        if (!reader.TryRead(out var number))
            return CloseCode.FrameEncoding;
        if (number >= pingsSent)
            return CloseCode.ProtocolViolation;
        while (pings.TryPeek(out var ping) && ping.Number <= number)
        {
            pings.Dequeue();
            if (ping.Number == number)
                OnProven(ping, now);
        }
        return null;
    }

    void OnProven(Ping ping, long now)
    {
        OnAnswered(ping.SentAt);
        var sample = Math.Max(1, now - ping.SentAt);
        var isSampled = RoundTrip.TryAdd(ping.Number, sample, ackDelay: 0, now);
        if (ping.Position > Sending.Confirmed)
        {
            // Counted over the whole round trip: answers may come in a bunch.
            var rate = (ping.Position - ping.ConfirmedThen) / (double)sample;
            if (isSampled)
                bytesPerMicrosecond = Math.Max(rate, bytesPerMicrosecond * 7 / 8);
            // First, or whoever reads the statistics in between sees more unsent than unacknowledged.
            TellSent(ping.Position);
            Sending.OnConfirmed(new Interval(Sending.Confirmed, ping.Position));
        }
        if (isSampled)
            OnRoundTrip(RoundTrip, now);
        JudgeLag(isSilent, now);
    }

    // A write says only that some buffer on the way took it. What is out beyond what the link carries in a round trip waits there, and counts as unsent.
    void TellSent(long confirmed)
    {
        var carried = (long)(bytesPerMicrosecond * RoundTrip.Lowest);
        Link.MarkSent(Math.Min(Sending.Sent, confirmed + Math.Max(LeastCarried, carried)));
    }

    protected override void Close(CloseWord word, long now)
    {
        if (!TryEnd(SessionEnding.Owed, word))
            return;
        endedAt = now;
        TellDown(now);
    }
}
