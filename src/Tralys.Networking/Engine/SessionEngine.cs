using Tralys.Networking.Boundary;
using Tralys.Networking.Packets;
using Tralys.Networking.Speed;
using Tralys.Networking.Streams;

namespace Tralys.Networking.Engine;

internal record SessionSetup
{
    public required bool IsServer { get; init; }
    public required WorkerLink<Hardware> Link { get; init; }
    public required NetLimits Limits { get; init; }
    public required NetLimits AdmittedLimits { get; init; }
    public required BlockPool<Hardware> Pool { get; init; }

    // The server's, at both ends.
    public required long SilenceLimit { get; init; }
    public long Now { get; init; }
}

// In this order: whatever comes after `Owed` is over.
internal enum SessionEnding
{
    None,

    // This end has closed it, and has yet to tell the peer.
    Owed,
    Said,

    // Closed by this end before anybody had proven to be there to be told.
    Unheard,

    // This end heard nothing for too long, so it tells nobody.
    GaveUp,

    // The peer closed it, or its link ended.
    Heard,

    // What goes on saying goodbye has the keys now.
    HandedOver,
}

[FramePath]
internal abstract class SessionEngine : IDisposable
{
    readonly NetLimits admittedLimits;
    PacketBudget budget;
    Closing closing;
    SleepWatch sleep;
    bool isAdmitted;

    protected enum Stage
    {
        Open,
        Dialling,

        // A client has chosen UDP and waits for the server to agree.
        Chosen,
    }

    protected SessionEngine(SessionSetup setup, long peerWindow)
    {
        admittedLimits = setup.AdmittedLimits;
        if (admittedLimits.LargestMessage > setup.Link.Link.Lane.LargestMessage)
            throw new ArgumentException(
                "the largest message does not fit half the loop's ring",
                nameof(setup)
            );
        (IsServer, Link) = (setup.IsServer, setup.Link);
        Sending = new SendStream(Link, peerWindow);
        Receiving = new ReceiveBuffer(
            setup.Pool,
            setup.Limits,
            Math.Max(setup.Limits.Window, admittedLimits.Window)
        );
        budget = new PacketBudget(setup.Now);
        sleep = new SleepWatch(setup.SilenceLimit);
        closing = new Closing(Link);
    }

    protected bool IsServer { get; }
    protected WorkerLink<Hardware> Link { get; }
    protected SendStream Sending { get; }
    protected ReceiveBuffer Receiving { get; }
    protected ref PacketBudget Budget => ref budget;
    protected long DrainEndsAt => closing.DrainEndsAt;
    protected Stage At { get; set; }
    protected SessionEnding Ending { get; set; }
    protected CloseWord Why { get; private set; }
    protected long BytesSent { get; set; }
    protected long BytesReceived { get; set; }

    public bool IsOpen => At == Stage.Open;

    // Closed by either side: nothing more is taken in.
    public bool IsEnding => Ending != SessionEnding.None;

    // Nothing is sent any more. After a peer's close, messages it sent before may still wait for the loop's ring.
    public bool IsOver => Ending > SessionEnding.Owed;
    public CloseWord? EndedWith => IsEnding ? Why : null;
    public int ReceivedBlocks => Receiving.Held;

    public abstract long Deadline(long now);

    public abstract void OnDeadline(long now);

    public abstract void OnResumed(bool runsRarely);

    public abstract void WriteGauges();

    protected LinkGauges WriteGauges(RoundTrip measured, bool isOnUdp)
    {
        var gauges = Link.Link.Gauges;
        gauges.RoundTrip = measured.Known;
        gauges.LowestRoundTrip = measured.Lowest;
        gauges.Variation = measured.IsMeasured ? measured.Variation : 0;
        gauges.BytesSent = BytesSent;
        gauges.BytesReceived = BytesReceived;
        gauges.IsOnUdp = isOnUdp;
        return gauges;
    }

    protected abstract void Close(CloseWord word, long now);

    // Everything the peer sent has been handed over.
    protected abstract void TellDown(long now);

    protected void Fail(CloseCode reason, long now) =>
        Close(CloseWord.Abort(reason, DownCause.Fault), now);

    // False when it has ended already: the first reason stays (C2).
    protected bool TryEnd(SessionEnding ending, CloseWord word)
    {
        if (IsEnding)
            return false;
        (Ending, Why) = (ending, word);
        return true;
    }

    // At a client, before a pass reads anything. True when its deadline is another one now.
    public bool LookAtCalendar(long calendar, bool hasPaused, long now)
    {
        var isLate = sleep.Look(calendar, IsOpen && !IsEnding, now);
        // Told of one pause twice, it would trust what waited through it.
        if (sleep.HasLeapt && !hasPaused)
            OnResumed(runsRarely: false);
        if (!isLate)
            return false;
        Link.History.Note(Decision.Slept);
        return true;
    }

    protected void OnAnswered(long sentAt) => sleep.OnAnswered(sentAt);

    // While it is not silent, an answer may be on its way on a slow link.
    protected long SleepEndsAt(bool isSilent) => isSilent ? sleep.GivesUpAt : Micros.Never;

    protected void LookAtLink(long now)
    {
        // Until the session is open nothing is there to be sent, nor late.
        if (IsOpen && !IsEnding)
            Sending.Look(now);
        else
            Link.Look();
        if (isAdmitted || IsEnding || !Link.IsAdmitted)
            return;
        isAdmitted = true;
        Receiving.Admit(admittedLimits);
    }

    protected void CloseOnceDue(bool hasDelivered, long now)
    {
        if (!IsEnding && closing.Due(IsOpen, hasDelivered, now) is { } word)
            Close(word, now);
    }

    public void Deliver(long now)
    {
        // A peer that is cut off is heard no more, though it has yet to be told.
        if (Link.IsDown || (Ending == SessionEnding.Owed && Why.IsAbort))
            return;
        var isAllHanded = !IsOpen || Hand(now);
        if (!IsEnding)
            return;
        if (isAllHanded)
        {
            TellDown(now);
            return;
        }
        // Only messages the loop has no room for keep it from being Down, and whoever closes it wants none of them.
        Link.Look();
        if (Link.Close.IsAbort)
            Link.MarkDown(Why);
    }

    // False when the loop's ring has no room for the rest.
    bool Hand(long now)
    {
        var delivered = Delivery.Hand(Receiving, Link, now, out var messages);
        budget.ChargeMessages(messages, now);
        if (delivered == Delivered.TooLarge)
            Fail(CloseCode.MessageTooLarge, now);
        return delivered != Delivered.RingIsFull;
    }

    protected void OnRoundTrip(RoundTrip measured, long now)
    {
        if (measured.IsLatestFirst)
            Sending.Lag.StartOver();
        Sending.Lag.OnRoundTrip(measured.Adjusted, measured.Smoothed, now);
    }

    protected void JudgeLag(bool isSilent, long now)
    {
        if (Sending.Lag.Judge(now, isSilent))
            Link.SetBehind(Sending.Lag.IsBehind);
    }

    protected CloseCode? ReadLimit(long type, ref FrameReader reader)
    {
        // The limit on all streams together never binds.
        if (type is FrameType.MaxData or FrameType.DataBlocked)
            return reader.TryRead(out _) ? null : CloseCode.FrameEncoding;
        if (!reader.TryRead(out var stream) || !reader.TryRead(out var limit))
            return CloseCode.FrameEncoding;
        if (stream != 0)
            return StreamRules.Unknown(stream, IsServer, type == FrameType.MaxStreamData);
        if (type == FrameType.MaxStreamData)
            Sending.OnLimit(limit);
        return null;
    }

    protected CloseCode? ReadStream(
        long type,
        ref FrameReader reader,
        bool mayLeaveGaps,
        out Receipt receipt
    )
    {
        receipt = default;
        if (!reader.TryReadStream(type, out var stream, out var offset, out var data))
            return CloseCode.FrameEncoding;
        if (stream != 0)
            return StreamRules.Unknown(stream, IsServer, isLimit: false);
        if ((type & FrameType.StreamFin) != 0 || (!mayLeaveGaps && offset != Receiving.Received))
            return CloseCode.ProtocolViolation;
        receipt = Receiving.Write(offset, data);
        return receipt == Receipt.PastLimit ? CloseCode.FlowControl : null;
    }

    protected bool TryPutLimit(ref FrameWriter writer, out long limit)
    {
        if (!Receiving.TryTakeLimit(out limit))
            return false;
        writer.Put(FrameType.MaxStreamData);
        writer.Put((byte)0);
        writer.Put(limit);
        return true;
    }

    protected bool TryPutBlocked(ref FrameWriter writer, out long at)
    {
        if (!Sending.TryTakeBlocked(out at))
            return false;
        Link.History.Note(Decision.Blocked);
        writer.Put(FrameType.StreamDataBlocked);
        writer.Put((byte)0);
        writer.Put(at);
        return true;
    }

    // The length and the bytes follow.
    protected static void PutStreamHead(ref FrameWriter writer, long start)
    {
        writer.Put(
            (byte)(FrameType.Stream | FrameType.StreamHasOffset | FrameType.StreamHasLength)
        );
        writer.Put((byte)0);
        writer.Put(start);
    }

    public void GiveUpReceived() => Receiving.ReturnAll();

    public virtual void Dispose() => Receiving.ReturnAll();
}
