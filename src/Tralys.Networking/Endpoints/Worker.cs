using System.Collections.Concurrent;
using Tralys.Networking.Boundary;
using Tralys.Networking.Packets;
using Tralys.Networking.Udp;

namespace Tralys.Networking.Endpoints;

// One thread at a time is inside, and a pass never waits.
internal abstract class Worker<TSession> : IDisposable
    where TSession : Session<TSession>
{
    const int RestAfterDispose = 50;

    readonly TimerWheel<TSession> timers;
    readonly ConcurrentQueue<TSession> ready = new();
    readonly HashSet<TSession> touched = [];
    readonly Signal rest = new();
    long planned;

    // Behind whoever got the last room in the loop's ring, or it would get the next as well.
    int first;
    int servedCount;

    protected Worker(Lane<Hardware> lane, TimeProvider time, Func<TimeSpan>? stoodStill)
    {
        Lane = lane;
        Clock = new RunningClock(time, stoodStill);
        timers = new TimerWheel<TSession>(Clock.Now);
    }

    public RunningClock Clock { get; }
    public BlockPool<Hardware> ReceivePool { get; } = new();
    public byte[] Run { get; } = new byte[UdpSocket.LargestRun];
    public byte[] Incoming { get; } = new byte[ShortPacket.LargestReceived];

    protected Lane<Hardware> Lane { get; }
    protected SwapList<TSession, Place> Sessions { get; } = new();

    // Any thread.
    protected int ServedCount => Volatile.Read(ref servedCount);

    // Nobody rings for what arrives at a UDP socket.
    protected abstract bool HasSockets { get; }
    protected abstract bool HasPackets { get; }

    // Whoever is new, and all packets that wait: before any timer is judged (M6).
    protected abstract void TakeIn(long now);

    protected abstract void OnFault(Exception fault);

    protected abstract void LetGo();

    protected virtual void EndPass(long now) => Lane.EndPass();

    // Any thread.
    public void Queue(TSession session)
    {
        if (Interlocked.Exchange(ref session.IsQueued, 1) == 0)
            ready.Enqueue(session);
        Lane.Bell.Wake();
    }

    // True when anything moved.
    public bool Pump()
    {
        if (!TryEnter())
            return false;
        try
        {
            return PumpInside();
        }
        finally
        {
            Leave();
        }
    }

    // Waits for the bell or the next timer, and a millisecond at a time while there is a socket to watch.
    public void Park(TimeSpan atMost)
    {
        if (!TryEnter())
        {
            // Its bell rings for good, and a loop that asks nothing else would spin.
            rest.Wait(Math.Min(Micros.ToMilliseconds(atMost), RestAfterDispose));
            return;
        }
        try
        {
            var untilTimer = Clock.Until(timers.NextAt()) / Micros.Millisecond;
            var milliseconds = (int)Math.Min(Micros.ToMilliseconds(atMost), untilTimer + 1);
            if (HasSockets)
                milliseconds = Math.Min(1, milliseconds);
            var began = Clock.Raw;
            if (!HasPackets)
                Lane.Bell.Park(milliseconds);
            planned = Math.Min(milliseconds * Micros.Millisecond, Clock.Raw - began);
        }
        finally
        {
            Leave();
        }
    }

    bool PumpInside()
    {
        var hasPaused = Clock.Advance(planned);
        planned = 0;
        var now = Clock.Now;
        var hasRung = Lane.BeginPass();
        if (hasPaused)
            foreach (var session in Sessions)
                session.OnResumed(Clock.RunsRarely);
        // The loop does not say which links it wrote to. They come first, since any may have waited for room in its ring.
        if (hasRung)
            for (var i = 0; i < Sessions.Count; i++)
                Touch(Sessions[(first + i) % Sessions.Count]);
        TakeIn(now);
        while (ready.TryDequeue(out var session))
        {
            // A plain write could pass the reads of what is new, and lose what comes in between.
            Interlocked.Exchange(ref session.IsQueued, 0);
            Touch(session);
        }
        while (timers.TakeDue(now) is { } due)
            Touch(due);
        var hasMoved = touched.Count > 0;
        foreach (var session in touched)
        {
            var pushed = Lane.Pushed;
            Serve(session, now);
            if (Lane.Pushed != pushed)
                first = session.Index + 1;
        }
        touched.Clear();
        EndPass(now);
        return hasMoved;
    }

    protected void Add(TSession session)
    {
        Sessions.Add(session);
        Volatile.Write(ref servedCount, Sessions.Count);
        Touch(session);
    }

    protected void Touch(TSession session) => touched.Add(session);

    protected void Serve(TSession session, long now)
    {
        // Its link may still report after it is gone.
        if (session.Index < 0)
            return;
        try
        {
            session.Serve(now);
        }
        catch (Exception fault)
        {
            End(session, fault);
            return;
        }
        if (session.IsFinished)
            Drop(session);
        else
            timers.Set(session.Timer, session.NextAt);
    }

    // A fault while serving one session ends that one, and no other.
    protected void End(TSession session, Exception fault)
    {
        session.Link.MarkDown(CloseWord.Abort(NetReason.Fault, DownCause.Fault));
        // What failed may be what would send it.
        try
        {
            session.TellFault(Clock.Now);
        }
        catch (Exception) { }
        Drop(session);
        OnFault(fault);
    }

    void Drop(TSession session)
    {
        if (!Sessions.Remove(session))
            return;
        Volatile.Write(ref servedCount, Sessions.Count);
        session.SettleDown();
        timers.Set(session.Timer, Micros.Never);
        session.Dispose();
    }

    // Any thread. Whoever is inside meanwhile cleans up on its way out.
    public void Dispose()
    {
        if (Lane.Dispose())
            CleanUp();
    }

    // False once it is disposed.
    bool TryEnter()
    {
        if (Lane.TryEnter())
            return true;
        if (Lane.IsDisposed)
            return false;
        throw new InvalidOperationException("two threads pump or park one worker at once");
    }

    void Leave()
    {
        if (Lane.Leave())
            CleanUp();
    }

    void CleanUp()
    {
        foreach (var session in Sessions)
            session.End();
        Sessions.Clear();
        LetGo();
        Lane.EndPass();
    }

    protected readonly struct Place : IPlace<TSession>
    {
        public static ref int Of(TSession session) => ref session.Index;
    }
}
