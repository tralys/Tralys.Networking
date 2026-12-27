using Tralys.Networking.Boundary;
using Tralys.Networking.Packets;
using Tralys.Networking.Paths;
using Tralys.Networking.Streams;

namespace Tralys.Networking.Engine;

internal sealed partial class QuicCore
{
    // What costs more than reading it, in frames: an answer of 1,200 bytes, and packets looked at for an ack.
    const int FramesPerChallenge = 512;
    const int WalkedPerFrame = 16;
    const int RangesPerFrame = 8;

    public void OnPacket(Span<byte> packet, Route from, long now)
    {
        if (IsEnding)
            return;
        // Before the header is looked at: a reset may have any.
        if (paths.IsReset(from, packet))
        {
            TryEnd(SessionEnding.Heard, CloseWord.Abort(0, DownCause.Forgotten));
            return;
        }
        var numberAt = ShortPacket.NumberAt(hasId: IsServer);
        if (packet.Length < numberAt || packet.Length > ShortPacket.Datagram)
            return;
        if ((packet[0] & HeaderFlags.Form) != HeaderFlags.Short)
            return;
        var id =
            IsServer && ShortPacket.TryReadId(packet, out var value) ? paths.SequenceOf(value) : -1;
        if (IsServer && id < 0)
            return;
        var timeout = recovery.RoundTrip.Timeout;
        switch (opener.Open(packet, numberAt, out var number, out var bodyAt))
        {
            case Opening.Genuine:
                break;
            case Opening.Copy:
                if (number == newestUseful)
                    Move(paths.OnCopyOfNewest(from, id, timeout, now), now);
                return;
            case Opening.Forged when opener.Failures >= MostFailures:
                Fail(CloseCode.AeadLimitReached, now);
                return;
            default:
                return;
        }
        firstReceived = Math.Min(firstReceived, number);
        packetsReceived++;
        BytesReceived += packet.Length;
        paths.OnPacket(from, packet.Length);
        if (!Budget.TrySpend(now))
            return;
        if ((packet[0] & HeaderFlags.Reserved) != 0)
        {
            Fail(CloseCode.ProtocolViolation, now);
            return;
        }
        var isUseful = Read(packet[bodyAt..^PacketKey.TagSize], number, from, id, now);
        if (isUseful && number > newestUseful && !IsEnding)
        {
            newestUseful = number;
            Move(paths.OnNewest(from, id, timeout, now), now);
        }
    }

    // True when it held more than frames that only probe a path.
    bool Read(ReadOnlySpan<byte> payload, long number, Route from, long id, long now)
    {
        if (payload.Length == 0)
        {
            Fail(CloseCode.ProtocolViolation, now);
            return false;
        }
        var reader = new FrameReader(payload);
        var isEliciting = false;
        var isUseful = false;
        var isKept = true;
        var frames = 0L;
        var walked = recovery.Walked;
        while (reader.Left > 0)
        {
            var before = reader.Left;
            if (!reader.TryRead(out var type) || type > FrameType.HandshakeDone)
            {
                Fail(CloseCode.FrameEncoding, now);
                return false;
            }
            if (before - reader.Left > 1)
            {
                Fail(CloseCode.ProtocolViolation, now);
                return false;
            }
            if (type == FrameType.Padding)
            {
                reader.SkipPadding();
                continue;
            }
            frames += type == FrameType.PathChallenge ? FramesPerChallenge : 1;
            isEliciting |=
                type
                    is not (
                        FrameType.Ack
                        or FrameType.AckWithEcn
                        or FrameType.CloseTransport
                        or FrameType.CloseApplication
                    );
            isUseful |=
                type
                    is not (
                        FrameType.PathChallenge
                        or FrameType.PathResponse
                        or FrameType.NewConnectionId
                    );
            if (ReadFrame((byte)type, ref reader, ref isKept, from, id, now) is { } error)
            {
                Fail(error, now);
                return false;
            }
            if (IsOver)
                return isUseful;
        }
        Budget.ChargeFrames(frames + ((recovery.Walked - walked) / WalkedPerFrame));
        if (isKept)
            acks.OnReceived(number, isEliciting, now);
        else
            acks.OnRefused();
        return isUseful;
    }

    CloseCode? ReadFrame(
        byte type,
        ref FrameReader reader,
        ref bool isKept,
        Route from,
        long id,
        long now
    )
    {
        switch (type)
        {
            case FrameType.Ping:
                return null;
            case FrameType.Ack or FrameType.AckWithEcn:
                return ReadAck(ref reader, type == FrameType.AckWithEcn, now);
            case >= FrameType.Stream and <= (FrameType.Stream | 0x07):
                if (At == Stage.Dialling)
                    return CloseCode.ProtocolViolation;
                if (ReadStream(type, ref reader, mayLeaveGaps: true, out var receipt) is { } broken)
                    return broken;
                isKept &= receipt == Receipt.Kept;
                // HANDSHAKE_DONE may be lost, and a close may come before it is sent again.
                OnAgreed();
                return null;
            case FrameType.HandshakeDone:
                return ReadHandshakeDone();
            case FrameType.MaxData
            or FrameType.DataBlocked
            or FrameType.MaxStreamData
            or FrameType.StreamDataBlocked:
                return ReadLimit(type, ref reader);
            case FrameType.NewConnectionId:
                return paths.ReadNewId(ref reader, now);
            case FrameType.RetireConnectionId:
                return paths.ReadRetired(ref reader, id);
            case FrameType.PathChallenge or FrameType.PathResponse:
                if (!reader.TryReadFixed(out var data))
                    return CloseCode.FrameEncoding;
                if (type == FrameType.PathChallenge)
                    paths.OnChallenge(from, data);
                else
                    Move(paths.OnAnswer(data, recovery.RoundTrip.Timeout, now), now);
                return null;
            case FrameType.CloseTransport or FrameType.CloseApplication:
                return ReadClose(ref reader, type == FrameType.CloseTransport, from);
            default:
                return CloseCode.ProtocolViolation;
        }
    }

    CloseCode? ReadAck(ref FrameReader reader, bool hasEcn, long now)
    {
        if (!AckRanges.TryRead(ref reader, out var ranges, out var delay))
            return CloseCode.FrameEncoding;
        Budget.ChargeFrames(ranges.Count / RangesPerFrame);
        if (hasEcn)
            for (var i = 0; i < 3; i++)
                if (!reader.TryRead(out _))
                    return CloseCode.FrameEncoding;
        if (
            !recovery.OnAck(
                ranges,
                AckTracker.ReadDelay(delay),
                now,
                out var news,
                endsSilence: silence.IsLong(now)
            )
        )
            return CloseCode.ProtocolViolation;
        OnAnswered(recovery.AnsweredAt);
        switch (news.Heard)
        {
            case Heard.OnPath:
                silence.OnHeard(now);
                Link.SetSilent(false);
                paths.OnHeard();
                break;
            case Heard.Elsewhere:
                silence.OnHeardElsewhere(now);
                break;
        }
        if (news.IsSampled)
            OnRoundTrip(recovery.RoundTrip, now);
        JudgeLag(silence.IsSilent, now);
        return null;
    }

    CloseCode? ReadHandshakeDone()
    {
        if (IsServer || At == Stage.Dialling)
            return CloseCode.ProtocolViolation;
        OnAgreed();
        return null;
    }

    void OnAgreed()
    {
        if (At != Stage.Chosen)
            return;
        At = Stage.Open;
        Link.MarkUp();
    }

    CloseCode? ReadClose(ref FrameReader reader, bool isTransport, Route from)
    {
        if (!reader.TryReadClose(isTransport, out var said))
            return CloseCode.FrameEncoding;
        TryEnd(SessionEnding.Heard, CloseWord.FromPeer(said));
        closedFrom = paths.IsProven ? from : null;
        return null;
    }
}
