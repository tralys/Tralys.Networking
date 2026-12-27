using Tralys.Networking.Packets;
using Tralys.Networking.Paths;

namespace Tralys.Networking.Engine;

internal sealed partial class QuicCore
{
    const int MostUnanswered = 8_192;

    long probedTo;

    // Fills `target` with packets for one route that can leave in one call: all full but the last.
    public int WriteRun(Span<byte> target, long now, out Route route)
    {
        var active = route = paths.Active;
        var total = 0;
        while (target.Length - total >= ShortPacket.Datagram)
        {
            if (total > 0 && paths.OwesProbe(now))
                break;
            var written = Write(target.Slice(total, ShortPacket.Datagram), now, out var to);
            if (total == 0)
                route = to;
            total += written;
            packetsSent += written > 0 ? 1 : 0;
            if (written < ShortPacket.Datagram || to != active)
                break;
        }
        BytesSent += total;
        return total;
    }

    public int Write(Span<byte> target, long now, out Route route)
    {
        route = paths.Active;
        if (IsOver)
            return WriteAnswer(target, ref route, now);
        Look(now);
        if (!IsEnding && recovery.Unanswered >= MostUnanswered)
        {
            GiveUp();
            return 0;
        }
        if (recovery.NextNumber >= PacketNumber.Last)
            Fail(CloseCode.NumbersExhausted, now);
        if (IsEnding)
            return WriteGoodbye(target, now);
        if (paths.TryTake(recovery.RoundTrip.Timeout, now, out var probing))
        {
            route = probing.Route;
            return WriteProbing(target, probing, now);
        }

        if (!paths.IsProven)
            return 0;

        if (
            Sending.Queued is > 0 and var queued
            && recovery.InFlight + ShortPacket.Datagram + queued > speed.Window
        )
            speed.OnHeldBack(now);
        var isProbe = recovery.ProbesDue > 0;
        if (!isProbe)
            probedTo = 0;
        var isPing = MayPing && silence.PingAt <= now;
        var sendsAck = SendsAck(now);
        var sendsData = HasRoom && speed.OpensAt <= now && Sending.TryPeek(out _);
        var sendsControl = (HasRoom || isProbe) && OwesControl;
        if (!(isProbe || isPing || sendsAck || sendsData || sendsControl))
            return 0;

        var packet = Next(route, now, out var number);
        var writer = packet.Begin(target);
        var content = new PacketContent();
        if (sendsAck || acks.IsOwed)
            content.Report = acks.Write(ref writer, now);
        var challenge = isPing ? paths.AskWithPing(now) : null;
        if (challenge is { } asked)
        {
            writer.Put(FrameType.PathChallenge);
            writer.PutFixed(asked);
        }
        if (isPing)
        {
            silence.OnPinged(now);
            writer.Put(FrameType.Ping);
        }
        if (sendsControl)
            PutControl(ref writer, ref content);
        if (isProbe || sendsData)
            PutStream(ref writer, ref content, isProbe, sendsData);
        var kind =
            isProbe || content.IsEliciting ? PacketKind.Eliciting
            : isPing ? PacketKind.Ping
            : PacketKind.AckOnly;
        if (isProbe && !isPing && !content.IsEliciting)
            writer.Put(FrameType.Ping);
        if (challenge is not null || (kind != PacketKind.AckOnly && !recovery.HasFullSizeArrived))
            writer.Take(writer.Room).Clear();
        var size = packet.Seal(target, ref writer, sealer);
        recovery.OnSent(number, size, kind, content, now);
        if (kind != PacketKind.AckOnly)
            silence.OnSent(now);
        return size;
    }

    ShortPacket Next(Route route, long now, out long number)
    {
        number = recovery.TakeNumber(now);
        var size = PacketNumber.Size(number, recovery.LargestAcknowledged);
        return new ShortPacket(paths.IdFor(route), number, size);
    }

    // A client answering on the path in use adds a PING, which makes it more than a probe and tells a server that strayed where it is.
    int WriteProbing(Span<byte> target, ProbingPacket probing, long now)
    {
        var packet = Next(probing.Route, now, out var number);
        var writer = packet.Begin(target, probing.Size);
        var content = new PacketContent();
        if (probing.Response is { } response)
        {
            content.IsAnswer = true;
            writer.Put(FrameType.PathResponse);
            writer.PutFixed(response);
        }
        if (probing.Challenge is { } challenge)
        {
            writer.Put(FrameType.PathChallenge);
            writer.PutFixed(challenge);
        }
        var isUseful = !IsServer && IsOpen && probing.Route == paths.Active;
        if (isUseful)
        {
            if (acks.HasAny)
                content.Report = acks.Write(ref writer, now);
            writer.Put(FrameType.Ping);
            silence.OnSent(now);
        }
        writer.Take(writer.Room).Clear();
        var size = packet.Seal(target, ref writer, sealer);
        var kind = isUseful ? PacketKind.Ping : PacketKind.Probing;
        recovery.OnSent(number, size, kind, content, now);
        return size;
    }

    int WriteAnswer(Span<byte> target, ref Route route, long now)
    {
        if (closedFrom is not { } from)
            return 0;
        closedFrom = null;
        // The packet that closed may have ended the search too, and with it the socket it came by.
        route = IsServer || paths.IdFor(from) is not null ? from : paths.Active;
        return Next(route, now, out _).WriteClose(target, sealer, CloseCode.NoError);
    }

    // Until somebody has proven to be there, nobody is told.
    int WriteGoodbye(Span<byte> target, long now)
    {
        var size = 0;
        if (paths.IsProven)
            size = Next(paths.Active, now, out _).WriteClose(target, sealer, Why.Code);
        Ending = size > 0 ? SessionEnding.Said : SessionEnding.Unheard;
        Link.MarkDown(Why);
        return size;
    }

    bool OwesControl =>
        Receiving.IsLimitDue || Sending.IsBlockedUntold || owesHandshakeDone || paths.OwesId;

    void PutControl(ref FrameWriter writer, ref PacketContent content)
    {
        if (owesHandshakeDone)
        {
            owesHandshakeDone = false;
            writer.Put(FrameType.HandshakeDone);
            content.IsHandshakeDone = true;
        }
        if (TryPutLimit(ref writer, out var limit))
            content.Limit = limit;
        if (TryPutBlocked(ref writer, out var at))
            content.BlockedAt = at;
        if (paths.TryPutId(ref writer, out var sequence))
            content.IdSequence = sequence;
    }

    // The first probe carries the lowest unconfirmed bytes even when no loss has shown: they are what holds the peer up. The next goes on from there.
    void PutStream(ref FrameWriter writer, ref PacketContent content, bool isProbe, bool sendsData)
    {
        while (
            isProbe
            && Sending.TryPeekUnconfirmed(probedTo, out var unprobed)
            && PutPiece(ref writer, ref content, unprobed)
        )
            probedTo = content.Pieces[^1].End;
        while (Sending.TryPeek(out var next))
        {
            var isNew = next.Start == Sending.Sent;
            if (isNew && !sendsData && content.Pieces.Length > 0)
                return;
            if (!PutPiece(ref writer, ref content, next))
                return;
        }
        if (isProbe && content.Pieces.Length == 0 && Sending.TryPeekUnconfirmed(0, out var again))
            PutPiece(ref writer, ref content, again);
    }

    bool PutPiece(ref FrameWriter writer, ref PacketContent content, Interval piece)
    {
        var room = writer.Room - (2 + Varint.Size(piece.Start) + Varint.TwoBytes);
        if (room <= 0 || content.IsFull)
            return false;
        var length = (int)Math.Min(piece.Length, room);
        piece = piece with { End = piece.Start + length };
        PutStreamHead(ref writer, piece.Start);
        Varint.WriteTwoBytes(writer.Take(Varint.TwoBytes), length);
        Sending.CopyTo(piece, writer.Take(length));
        Sending.MarkSent(piece);
        Link.MarkSent(Sending.Sent);
        content.Add(piece);
        return true;
    }
}
