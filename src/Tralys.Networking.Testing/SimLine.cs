namespace Tralys.Networking.Testing;

// One way through a path. What comes faster than its rate waits for its turn.
sealed class SimLine(Func<long> now, Action<long, Action> at, Func<SimPath> path, SimRandom random)
{
    const long Second = TimeSpan.TicksPerSecond;

    readonly Queue<Passing> waiting = new();
    readonly Queue<Action> wantRoom = new();

    // Behind the first, which is on its way already.
    long queued;
    int? rate;
    long sendsSince;

    // Of the first, in bytes times ticks a second. Kept through a change of rate, or a path that changes all the time would send nothing.
    long sent;
    long looksAt = long.MaxValue;

    readonly record struct Passing(int Bytes, Action<long> Leave);

    // Whoever changes the path calls this.
    public void Look()
    {
        Settle();
        Arm();
    }

    // Calls `leave` with the moment its last byte is through, at once where there is no rate.
    public void Enter(int bytes, Action<long> leave)
    {
        Settle();
        if (waiting.Count == 0)
            (sendsSince, sent) = (now(), 0);
        else
            queued += bytes;
        waiting.Enqueue(new Passing(bytes, leave));
        Look();
    }

    public bool HasRoom(int bytes)
    {
        Settle();
        return waiting.Count == 0 || queued + bytes <= path().QueueBytes;
    }

    // Calls `tell` once, when no more waits than may.
    public void AwaitRoom(Action tell)
    {
        wantRoom.Enqueue(tell);
        Look();
    }

    // A UDP packet, which may be lost, or arrive twice.
    public void Carry(int bytes, Action arrive)
    {
        var sentOn = path();
        if (
            !sentOn.IsUp
            || !sentOn.PassesUdp
            || bytes > sentOn.LargestPacket
            || random.Below(100) < sentOn.LossPercent
            || !HasRoom(bytes)
        )
            return;
        var copies = random.Below(100) < sentOn.TwicePercent ? 2 : 1;
        Enter(
            bytes,
            through =>
            {
                for (var i = 0; i < copies; i++)
                    at(through + path().DelayBy(random), ArriveIfUp);
            }
        );

        void ArriveIfUp()
        {
            if (path() is { IsUp: true, PassesUdp: true })
                arrive();
        }
    }

    void Settle()
    {
        var present = now();
        LetGo(present);
        var next = path().BytesPerSecond;
        if (next == rate)
            return;
        if (waiting.Count > 0)
            sent += (present - sendsSince) * (rate ?? 0);
        (sendsSince, rate) = (present, next);
        LetGo(present);
    }

    void LetGo(long until)
    {
        while (waiting.TryPeek(out var first))
        {
            var left = Left(first);
            if (sendsSince + left > until)
                return;
            sendsSince += left;
            sent += (left * (rate ?? 0)) - (first.Bytes * Second);
            waiting.Dequeue();
            if (waiting.TryPeek(out var second))
                queued -= second.Bytes;
            first.Leave(sendsSince);
        }
    }

    long Left(Passing first) =>
        rate is { } perSecond
            ? Math.Max(0, ((first.Bytes * Second) - sent + perSecond - 1) / perSecond)
            : 0;

    void Arm()
    {
        if (wantRoom.Count > 0 && HasRoom(0))
            LookAt(now());
        else if (waiting.TryPeek(out var first))
            LookAt(sendsSince + Left(first));
    }

    void LookAt(long when)
    {
        if (when >= looksAt)
            return;
        looksAt = when;
        at(when, () => OnTime(when));
    }

    void OnTime(long when)
    {
        if (when != looksAt)
            return;
        looksAt = long.MaxValue;
        for (var count = HasRoom(0) ? wantRoom.Count : 0; count > 0; count--)
            wantRoom.Dequeue()();
        Look();
    }
}
