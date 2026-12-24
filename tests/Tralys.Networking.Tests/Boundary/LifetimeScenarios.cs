using Tralys.Networking.Boundary;
using Tralys.Networking.Tests.Boundary.Checker;

namespace Tralys.Networking.Tests.Boundary;

sealed class DoorbellAlone(int timeouts, bool wakes = false) : Scenario
{
    const int Rings = 2;

    public override string[] Threads => ["owner", "ringer0", "ringer1"];

    public override object? Body(int thread)
    {
        var bell = new Doorbell<Model>("bell", 0);
        var work = new Cell[2];
        for (var i = 0; i < work.Length; i++)
            Model.Name(ref work[i], "work", i, 0);
        if (thread > 0)
        {
            for (var i = 1; i <= Rings; i++)
            {
                Model.Write(ref work[thread - 1], i);
                if (wakes && thread == 1)
                    bell.Wake();
                else
                    bell.Ring();
            }
            return null;
        }
        for (var left = timeouts; ; left--)
        {
            Replay.Current.Checkpoint(0, Math.Max(left, 0));
            bell.Take();
            var isDone = true;
            foreach (ref var cell in work.AsSpan())
                isDone &= Model.Read(ref cell) == Rings;
            if (isDone)
                return null;
            bell.Park(left > 0 ? 5 : -1);
        }
    }
}

// Once everybody has said what there was to say, the owner sleeps.
sealed class RestsAfterWake : Scenario
{
    public override string[] Threads => ["owner", "waker", "ringer"];
    public override bool MayRest => true;

    public override object? Body(int thread)
    {
        var bell = new Doorbell<Model>("bell", 0);
        var work = new Cell[2];
        for (var i = 0; i < work.Length; i++)
            Model.Name(ref work[i], "work", i, 0);
        if (thread == 1)
        {
            Model.Write(ref work[0], 1);
            bell.Wake();
            return null;
        }
        if (thread == 2)
        {
            if (Model.Choose(2) == 1)
                return null;
            Model.Write(ref work[1], 1);
            bell.Ring();
            return null;
        }
        while (true)
        {
            Replay.Current.Checkpoint(0);
            bell.Take();
            var seen = Model.Read(ref work[0]);
            Model.Read(ref work[1]);
            Replay.Current.Live = seen;
            bell.Park(-1);
        }
    }

    public override string? Rest(object?[] live, bool[] isDone) =>
        live[0] is 1L ? null : "the owner sleeps beside work it was woken for";
}

sealed class DrainWhileAccepting : BoundaryScenario
{
    const uint Reason = 5;

    protected override int LinkCount => 2;
    protected override bool AreKnown => false;

    protected override object Run(int thread) => thread == 0 ? RunLoop() : RunWorker();

    LoopResult RunLoop()
    {
        var result = new LoopResult();
        if (Model.Choose(2) == 1)
            while (Loop.TryReceive(out var arrival))
            {
                Handle(arrival, result);
                if (arrival is { Kind: ReceivedKind.Up, Link: { } link } && Append(link, 1))
                    result.Accepted++;
            }
        Loop.BeginDrain(Reason);
        while (true)
        {
            Checkpoint(1, result);
            while (Loop.TryReceive(out var arrival))
            {
                Handle(arrival, result);
                Checkpoint(2, result);
            }
            if (Loop.IsDrained)
            {
                result.Rented = Pool.Rented;
                return result;
            }
            Loop.Bell.Park(-1);
        }
    }

    WorkerResult RunWorker()
    {
        var result = new WorkerResult();
        while (true)
        {
            Checkpoint(0, result);
            Lane.BeginPass();
            var hasMoved = false;
            var drain = Lane.DrainRequest;
            if (!drain.IsSet && result.Accepted < LinkCount)
            {
                Carriers[result.Accepted++].Link.MarkUp();
                hasMoved = true;
            }
            var isAnyLeft = false;
            foreach (var carrier in Carriers.AsSpan(0, result.Accepted))
            {
                if (carrier.Link.IsDown)
                    continue;
                if (drain.IsSet)
                    carrier.Link.Link.RequestClose(drain);
                carrier.Link.Look();
                hasMoved |= carrier.SendAll();
                carrier.Acknowledge();
                if (carrier.IsAllAcknowledged)
                    carrier.Link.MarkDown(carrier.Link.Close);
                isAnyLeft |= !carrier.Link.IsDown;
            }
            var isDrained = drain.IsSet && !isAnyLeft;
            if (isDrained)
                Lane.MarkDrained();
            Lane.EndPass();
            if (isDrained)
            {
                result.Sent = Carriers.Sum(carrier => carrier.Sent);
                return result;
            }
            if (!hasMoved)
                Lane.Bell.Park(-1);
        }
    }

    public override string? Final(object?[] results, Func<string, long> memory)
    {
        if (results is not [LoopResult loop, WorkerResult worker])
            return "no results";
        if (worker.Accepted != loop.Downs)
            return $"drained while a connection lived: {worker.Accepted} accepted, {loop.Downs} Downs";
        if (worker.Sent < loop.Accepted)
            return "LOST: a drain left accepted bytes unsent";
        return loop.Rented != 0 ? "LEAK after a drain" : null;
    }
}

sealed class DisposeRace : BoundaryScenario
{
    const int Closed = 1;

    Cell socket;

    public override string[] Threads => ["loop", "worker", "other"];

    protected override void AddCells()
    {
        socket = default;
        Model.NamePlain(ref socket, "socket", 0);
    }

    protected override object? Run(int thread)
    {
        var result = new WorkerResult();
        if (thread == 0)
        {
            if (Lane.Dispose())
                CleanUp(result);
            return result;
        }
        if (thread == 2)
        {
            Links[0].RequestClose(CloseWord.Abort(2));
            return result;
        }
        for (var timeouts = 1; ; timeouts = 0)
        {
            Checkpoint(0, result, timeouts);
            if (!TryEnter())
                return result;
            Lane.BeginPass();
            UseSocket();
            Carriers[0].Link.Look();
            if (!Lane.Leave())
            {
                if (!TryEnter())
                    return result;
                UseSocket();
                Lane.Bell.Park(timeouts > 0 ? 5 : -1);
                if (!Lane.Leave())
                    continue;
            }
            CleanUp(result);
        }
    }

    bool TryEnter()
    {
        var isInside = Lane.TryEnter();
        Violation.Unless(isInside || Lane.IsDisposed, "shut to the worker, but not disposed");
        return isInside;
    }

    void UseSocket() =>
        Violation.Unless(Model.PlainGet(ref socket) != Closed, "the worker used a closed socket");

    void CleanUp(WorkerResult result)
    {
        Violation.Unless(Model.PlainGet(ref socket) != Closed, "cleaned up twice");
        Model.PlainSet(ref socket, Closed);
        result.HasCleanedUp = true;
    }

    public override string? Final(object?[] results, Func<string, long> memory) =>
        memory("socket0") == Closed ? null : "LEAK: nobody closed the socket";
}

sealed class AdmitRace(bool waitsForAdmit) : BoundaryScenario
{
    protected override bool AreKnown => false;
    protected override bool AreAdmitted => false;
    protected override int Blocks => 0;

    protected override object? Run(int thread)
    {
        var link = Links[0];
        if (thread == 0)
        {
            var result = new LoopResult();
            while (result.Ups == 0)
                if (Loop.TryReceive(out var arrival))
                    Handle(arrival, result);
                else
                    Loop.Bell.Park(-1);
            if (waitsForAdmit || Model.Choose(2) == 0)
            {
                link.Admit(cap: 100);
                link.Admit(cap: 100);
            }
            ReceiveUntil(() => result.Downs == 1, result);
            link.Admit(cap: 100);
            return result;
        }
        var worker = Carriers[0].Link;
        worker.MarkUp();
        Lane.EndPass();
        while (waitsForAdmit)
        {
            Lane.BeginPass();
            if (worker.IsAdmitted)
                break;
            Lane.Bell.Park(-1);
        }
        worker.MarkDown(CloseWord.Abort(0, DownCause.Timeout));
        Lane.EndPass();
        return null;
    }
}
