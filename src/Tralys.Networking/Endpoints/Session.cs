using System.Security.Cryptography;
using Tralys.Networking.Boundary;
using Tralys.Networking.Dialling;
using Tralys.Networking.Engine;
using Tralys.Networking.Links;
using Tralys.Networking.Paths;
using Tralys.Networking.Records;
using Tralys.Networking.Udp;

namespace Tralys.Networking.Endpoints;

// One connection as its worker sees it: the link it was dialled on, and the engine of the carrier it ends on.
internal abstract class Session<TSelf> : IDisposable
    where TSelf : Session<TSelf>
{
    public static readonly CloseWord CutOff = CloseWord.Abort(0);

    const int MostRounds = 8;
    const long LinkLingers = 10 * Micros.Second;
    const int ReadsPerServe = 8;

    readonly Worker<TSelf> worker;
    LinkStream? stream;

    // In one place for good, so that wiping it leaves no copy behind.
    byte[] outgoing = GC.AllocateUninitializedArray<byte>(RecordCore.LargestWrite, pinned: true);
    bool holdsLogin;
    bool hasLinkEnded;
    bool isEndingLink;
    bool hasSpoken;
    bool hasGivenUp;
    ClosedSession? closed;
    int readsLeft;
    long linkGoneAt = Micros.Never;

    protected Session(Worker<TSelf> worker, ILinkTransport transport, WorkerLink<Hardware> link)
    {
        this.worker = worker;
        stream = new LinkStream(transport, Queue);
        Link = link;
        Timer = new TimerWheel<TSelf>.Timer((TSelf)this);
    }

    public WorkerLink<Hardware> Link { get; }
    public TimerWheel<TSelf>.Timer Timer { get; }
    public long NextAt { get; private set; }
    public bool IsFinished { get; private set; }

    // Its place in its worker's list.
    public int Index = -1;

    // Set when its link has something for its worker, until the worker looks.
    public int IsQueued;

    protected RecordCore? Records { get; private set; }
    protected QuicCore? Core => Dial.Core;
    protected abstract Dial Dial { get; }

    // Whoever is told to make room gets no time to say goodbye.
    protected virtual bool IsCutOff => false;

    // Down is not yet told: on TLS the last bytes may still be on their way, on UDP the goodbye may be lost.
    public bool MayStillTell => Records is not null || closed is { IsTelling: true };

    protected bool IsClosed => closed is not null;

    protected Exception? LinkFailure => stream?.Failure;

    // Never both: a login that ends on TLS has let go of the engine it tried UDP with.
    SessionEngine? Engine => Records ?? (SessionEngine?)Core;

    // Null until the login has ended on TLS.
    protected abstract RecordCore? CreateRecords(long now);

    protected abstract void Send(ReadOnlySpan<byte> packets, Route to);

    // Blocks filled with what the loop has not taken yet.
    public int ReceivedBlocks => Engine?.ReceivedBlocks ?? 0;

    // Any thread.
    protected void Queue() => worker.Queue(Timer.Owner);

    public void OnResumed(bool runsRarely)
    {
        Link.History.Note(
            Decision.StoodStill,
            (int)Math.Min(worker.Clock.LastPause / Micros.Millisecond, int.MaxValue)
        );
        Engine?.OnResumed(runsRarely);
    }

    public bool LookAtCalendar(long calendar, long now) =>
        Engine?.LookAtCalendar(calendar, worker.Clock.HasPaused, now) == true;

    protected virtual void Report() => Engine?.WriteGauges();

    protected virtual void OnHeard() { }

    // One of its reads may have to unpack any amount, and whoever pumps once a frame would get no more than one a frame aside.
    protected virtual bool IsStranger => false;

    public void Serve(long now)
    {
        readsLeft = ReadsPerServe;
        for (var round = 0; round < MostRounds; round++)
        {
            ReadLink(now);
            Dial.OnTime(now);
            // Only the two above may change which one it is.
            var engine = Engine;
            Records?.Look(now);
            engine?.Deliver(now);
            WriteLink(now);
            SendPackets(now);
            LeaveLink(now);
            SettleDown();
            Report();
            if (IsDone(now))
            {
                IsFinished = true;
                return;
            }
            NextAt = NextDeadline(engine, now);
            if (NextAt > now)
                return;
            engine?.OnDeadline(now);
        }
        NextAt = now + Micros.Millisecond;
    }

    long NextDeadline(SessionEngine? engine, long now)
    {
        var at = Math.Min(Dial.Deadline, engine?.Deadline(now) ?? Micros.Never);
        if (stream is not null)
            at = Math.Min(at, linkGoneAt);
        return closed?.IsDone(now) == false ? Math.Min(at, closed.Deadline) : at;
    }

    void SendPackets(long now)
    {
        if (Core is not { } core)
            return;
        var run = worker.Run;
        while (core.WriteRun(run, now, out var route) is > 0 and var length)
            Send(run.AsSpan(0, length), route);
        if (!core.IsOver)
            return;
        // Before anyone asks whether this session is done: what it leaves behind still has something to say.
        closed ??= core.TakeClosed(now);
        if (closed?.Tell(run, now) is > 0 and var said)
            Send(run.AsSpan(0, said), closed.Route);
    }

    public void TellFault(long now)
    {
        Core?.Close(CloseWord.Abort(CloseCode.InternalError, DownCause.Fault));
        SendPackets(now);
    }

    protected void OnLatePacket(Span<byte> packet, Route from)
    {
        if (closed?.OnPacket(packet, from, worker.Run) is > 0 and var length)
            Send(worker.Run.AsSpan(0, length), from);
    }

    void ReadLink(long now)
    {
        while (stream is not null && !hasLinkEnded)
        {
            if (Records?.RestsUntil(now) > now)
                return;
            // One that never stops talking has to take turns with the others.
            if (readsLeft-- <= 0)
            {
                Queue();
                return;
            }
            var read = stream.TryRead(out var bytes, IsStranger);
            if (read == LinkRead.Nothing)
                return;
            if (read == LinkRead.Ended)
            {
                hasLinkEnded = true;
                Dial.OnLinkEnded();
                Records?.OnPeerEnded(now);
                return;
            }
            OnHeard();
            var isLogin = Records is null;
            if (isLogin)
            {
                Dial.OnBytes(ref bytes, now);
                Records = CreateRecords(now);
            }
            if (!bytes.IsEmpty)
                Records?.OnBytes(bytes, now);
            // The keys of UDP come this way, and nobody may find them here later (S9).
            if (isLogin)
                stream.Wipe();
        }
    }

    void WriteLink(long now)
    {
        while (stream is not null)
        {
            if (stream.FinishedWriting())
            {
                WipeLogin();
                if (stream.HasFailedToWrite)
                    Records?.OnWriteFailed();
                else
                    Records?.OnWritten();
            }
            if (stream.IsWriting || isEndingLink)
                return;
            var length = stream.HasFailedToWrite ? 0 : NextWrite(now);
            if (length > 0)
            {
                stream.Write(outgoing.AsMemory(0, length));
                continue;
            }
            if (!(Records?.HasSaidAll ?? Dial.IsLinkDone))
                return;
            isEndingLink = true;
            if (!stream.HasFailedToWrite)
                stream.EndWriting();
        }
    }

    int NextWrite(long now)
    {
        var length = 0;
        while (Dial.Outgoing.TryDequeue(out var message))
        {
            message.CopyTo(outgoing, length);
            length += message.Length;
            CryptographicOperations.ZeroMemory(message);
            hasSpoken = holdsLogin = true;
        }
        return length > 0 ? length : Records?.Write(outgoing, now) ?? 0;
    }

    // A login's link is let go once both sides have ended it, or the other will not. On TLS the engine says when.
    void LeaveLink(long now)
    {
        if (stream is null || Records is not null || !Dial.IsLinkDone)
            return;
        if (linkGoneAt == Micros.Never)
            linkGoneAt = hasSpoken && !IsCutOff ? now + LinkLingers : now;
        var isAtRest = isEndingLink && !stream.IsWriting;
        if (!(hasLinkEnded && isAtRest) && now < linkGoneAt)
            return;
        stream.Dispose();
        stream = null;
        WipeLogin();
        outgoing = [];
    }

    // Welcome holds both secrets, and the write of it may never end (S9).
    void WipeLogin()
    {
        if (holdsLogin)
            CryptographicOperations.ZeroMemory(outgoing);
        holdsLogin = false;
    }

    // What it received nobody will read any more, and it counts against what everybody together may hold.
    public void SettleDown()
    {
        if (!Link.IsDown || hasGivenUp)
            return;
        hasGivenUp = true;
        Engine?.GiveUpReceived();
        OnDown();
    }

    // Once, as soon as it is Down. It may still have a goodbye to repeat.
    protected virtual void OnDown() { }

    bool IsDone(long now)
    {
        if (!Link.IsDown)
            return false;
        if (IsCutOff)
            return true;
        if (Records is { } records)
            return records.IsFinished(now);
        return stream is null && Core is null or { IsOver: true } && closed?.IsDone(now) != false;
    }

    // Its server or client is going away, and the loop may still ask for what it has not heard.
    public void End()
    {
        Link.Link.RequestClose(CutOff);
        Link.Look();
        // The first reason stays (C2).
        Link.MarkDown(Engine?.EndedWith ?? Link.Close);
        Dispose();
    }

    public virtual void Dispose()
    {
        Dial.Dispose();
        stream?.Dispose();
        WipeLogin();
        Records?.Dispose();
        closed?.Dispose();
    }
}
