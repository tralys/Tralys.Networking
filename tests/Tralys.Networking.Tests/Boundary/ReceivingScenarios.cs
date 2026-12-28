using Tralys.Networking.Boundary;
using Tralys.Networking.Tests.Boundary.Checker;

namespace Tralys.Networking.Tests.Boundary;

enum Step
{
    Up,
    Message,
    Behind,
    CaughtUp,
    Silent,
    Heard,
    Move,
    Down,
}

sealed class Receiving(
    (Step Step, int Link)[] script,
    int slots = 1,
    bool rests = false,
    bool isOneAPass = false
) : BoundaryScenario
{
    readonly int links = script.Max(step => step.Link) + 1;
    PeerAddress moved = new(default);

    public override bool MayRest => rests;
    protected override int LinkCount => links;
    protected override int Slots => slots;
    protected override int Blocks => 0;
    protected override bool AreKnown => false;

    protected override void AddCells()
    {
        moved = new PeerAddress(default);
        Model.Register(moved);
    }

    protected override object Run(int thread) => thread == 0 ? RunLoop() : RunWorker();

    LoopResult RunLoop()
    {
        var result = new LoopResult();
        Replay.Current.Live = result;
        var downs = script.Count(step => step.Step == Step.Down);
        ReceiveUntil(() => !rests && result.Downs == downs, result);
        for (var link = 0; link < links; link++)
            Violation.Unless(
                MessagesFrom(link) == script.Count(step => step == (Step.Message, link)),
                "LOST: a received message never reached the application"
            );
        return result;
    }

    WorkerResult RunWorker()
    {
        var result = new WorkerResult();
        for (var at = 0; at < script.Length; )
        {
            Checkpoint(0, result, at);
            Lane.BeginPass();
            var hasMoved = false;
            while (at < script.Length && TryPlay(script[at], result))
            {
                at++;
                hasMoved = true;
                Checkpoint(1, result, at);
                if (isOneAPass)
                    break;
            }
            Lane.EndPass();
            if (!hasMoved && at < script.Length)
                Lane.Bell.Park(-1);
        }
        Replay.Current.Live = result;
        return result;
    }

    bool TryPlay((Step Step, int Link) next, WorkerResult result)
    {
        var carrier = Carriers[next.Link];
        switch (next.Step)
        {
            case Step.Up:
                carrier.Link.MarkUp();
                return true;
            case Step.Message:
                return carrier.Push();
            case Step.Behind or Step.CaughtUp:
                carrier.Link.SetBehind(result.IsBehind = next.Step == Step.Behind);
                return true;
            case Step.Silent or Step.Heard:
                carrier.Link.SetSilent(result.IsSilent = next.Step == Step.Silent);
                return true;
            case Step.Move:
                carrier.Link.SetAddress(result.Address = moved);
                return true;
            default:
                carrier.Link.MarkDown(CloseWord.Abort(1, DownCause.PeerReason));
                return true;
        }
    }

    public override string? Final(object?[] results, Func<string, long> memory) =>
        results[0] is LoopResult loop && loop.Why.Cause == DownCause.PeerReason
            ? null
            : "Down lost its cause";

    public override string? Rest(object?[] live, bool[] isDone)
    {
        if (!isDone[1])
            return "STUCK: the worker still holds messages and both sides are parked";
        if (live is not [LoopResult loop, WorkerResult worker])
            return "no results";
        var isSame =
            loop.IsBehind == worker.IsBehind
            && loop.IsSilent == worker.IsSilent
            && loop.Address?.Id == worker.Address?.Id;
        if (loop.Messages != script.Count(step => step.Step == Step.Message))
            return "LOST: a received message never reached the application";
        return isSame ? null : "the loop rests on a state the worker has left";
    }
}

// One connection's message waits for ring space while another's smaller one still fits. The waiting one is rung for all the same.
sealed class HeldBesideAnother : BoundaryScenario
{
    const int Messages = 4;

    protected override int LinkCount => 2;
    protected override int Slots => Messages;
    protected override int RingBytes => 4;
    protected override int Blocks => 0;

    protected override object? Run(int thread)
    {
        if (thread == 0)
        {
            for (var left = Messages; left > 0; )
            {
                Checkpoint(1, left);
                while (Loop.TryReceive(out var arrival))
                    left -= arrival.Kind == ReceivedKind.Message ? 1 : 0;
                if (left > 0)
                    Loop.Bell.Park(-1);
            }
            return null;
        }
        var waiting = new List<(int Link, int Length)> { (0, 2), (0, 1), (0, 2), (1, 1) };
        while (waiting.Count > 0)
        {
            Checkpoint(2, waiting);
            Lane.BeginPass();
            waiting.RemoveAll(message => TryPush(Links[message.Link], message.Length));
            Lane.EndPass();
            if (waiting.Count > 0)
                Lane.Bell.Park(-1);
        }
        return null;
    }

    bool TryPush(Link<Model> link, int length)
    {
        if (!Lane.TryReserve(length))
            return false;
        Lane.Fill(0, new byte[length]);
        Lane.Push(link, arrivedAt: 0);
        return true;
    }
}

// The worker looks at its link only when the loop rang, and at another thread's work whenever it is awake.
sealed class LooksWhenRung : BoundaryScenario
{
    const int Messages = 2;

    Cell work;

    public override string[] Threads => ["loop", "worker", "other"];

    protected override void AddCells()
    {
        work = default;
        Model.Name(ref work, "work", 0, 0);
    }

    protected override object? Run(int thread)
    {
        if (thread == 2)
        {
            Model.Write(ref work, 1);
            Lane.Bell.Wake();
            return null;
        }
        if (thread == 1)
        {
            RunWorker();
            return null;
        }
        Append(Links[0], 1);
        Loop.Flush();
        ReceiveUntil(() => MessagesFrom(0) == Messages, new LoopResult());
        return null;
    }

    void RunWorker()
    {
        var carrier = Carriers[0];
        for (var isTold = true; ; )
        {
            var isWorkSeen = Model.Read(ref work) == 1;
            if (isTold)
            {
                carrier.Link.Look();
                carrier.SendAll();
                while (carrier.Received < Messages && carrier.Push()) { }
            }
            Lane.EndPass();
            if (isWorkSeen && carrier is { Sent: 1, Received: Messages })
                return;
            Checkpoint(3, isWorkSeen);
            Lane.Bell.Park(-1);
            isTold = Lane.BeginPass();
        }
    }
}

// The loop opens the connection itself. One that never comes up ends in a Down alone.
sealed class Dial(bool succeeds) : BoundaryScenario
{
    protected override bool AreKnown => false;
    protected override int Blocks => 0;

    protected override object? Run(int thread)
    {
        if (thread == 1)
        {
            if (succeeds)
            {
                Carriers[0].Link.SetSilent(true);
                Lane.EndPass();
                Carriers[0].Link.MarkUp();
                Lane.EndPass();
            }
            Carriers[0].Link.MarkDown(CloseWord.Abort(0, DownCause.Refused));
            Lane.EndPass();
            return null;
        }
        Loop.Open(Links[0]);
        var ups = 0;
        while (true)
        {
            Checkpoint(1, ups);
            while (Loop.TryReceive(out var arrival))
            {
                if (arrival.Kind == ReceivedKind.Up)
                {
                    ups++;
                    continue;
                }
                if (arrival.Kind == ReceivedKind.Silent && ups == 1)
                    continue;
                Violation.Unless(arrival.Kind == ReceivedKind.Down, $"{arrival.Kind} from a dial");
                Violation.Unless(ups == (succeeds ? 1 : 0), $"{ups} Ups before Down");
                Violation.Unless(Loop.OpenCount == 0, "still open after Down");
                return null;
            }
            Loop.Bell.Park(-1);
        }
    }
}

sealed class BothWays(bool isAbort) : BoundaryScenario
{
    const int Messages = 2;
    const uint Reason = 2;

    public override string[] Threads => ["loop", "worker", "other"];
    protected override bool AreKnown => false;

    protected override object? Run(int thread)
    {
        if (thread == 0)
            return RunLoop();
        if (thread == 1)
            return RunWorker();
        Links[0].RequestClose(isAbort ? CloseWord.Abort(Reason) : CloseWord.Drain(Reason));
        return null;
    }

    LoopResult RunLoop()
    {
        var result = new LoopResult();
        while (true)
        {
            Checkpoint(100, result);
            while (Loop.TryReceive(out var arrival))
            {
                Handle(arrival, result);
                var answer = arrival.Kind switch
                {
                    ReceivedKind.Up => 2,
                    ReceivedKind.Message => 1,
                    _ => 0,
                };
                if (answer > 0 && Append(Links[0], answer))
                    result.Accepted += answer;
                Checkpoint(101, result);
            }
            Loop.Flush();
            if (result.Downs == 1)
                break;
            Loop.Bell.Park(-1);
        }
        Violation.Unless(MessagesFrom(0) == Messages, "a received message was lost");
        result.Rented = Pool.Rented;
        return result;
    }

    WorkerResult RunWorker()
    {
        var carrier = Carriers[0];
        var link = carrier.Link;
        link.MarkUp();
        Lane.EndPass();
        while (!link.IsDown)
        {
            Checkpoint(0);
            Lane.BeginPass();
            link.Look();
            var isAborted = link.Close.IsAbort;
            var hasMoved = false;
            while (carrier.Received < Messages && carrier.Push())
                hasMoved = true;
            if (!isAborted)
            {
                hasMoved |= carrier.SendAll();
                carrier.Acknowledge();
            }
            if (carrier.Received == Messages && (isAborted || carrier.IsAllAcknowledged))
                link.MarkDown(link.Close);
            Lane.EndPass();
            if (!hasMoved && !link.IsDown)
                Lane.Bell.Park(-1);
        }
        return new WorkerResult { Sent = carrier.Sent };
    }

    public override string? Final(object?[] results, Func<string, long> memory)
    {
        if (results is not [LoopResult loop, WorkerResult worker, _])
            return "no results";
        if (loop.Rented != 0)
            return "LEAK";
        return worker.Sent > loop.Accepted ? "more was sent than accepted" : null;
    }
}

sealed class TwoWorkers(bool goesDown) : Scenario
{
    public override string[] Threads => ["loop", "worker0", "worker1"];

    public override object? Body(int thread)
    {
        var loop = new LoopSide<Model>(2, 1, 2, new PoisoningPool<Model>());
        Link<Model>[] links = [new(0, loop.Lanes[0]), new(1, loop.Lanes[1])];
        Carrier[] carriers = [new(links[0]), new(links[1])];
        foreach (var link in links)
            link.IsAdmitted = true;
        if (thread > 0)
        {
            var carrier = carriers[thread - 1];
            var lane = loop.Lanes[thread - 1];
            carrier.Link.MarkUp();
            if (goesDown)
            {
                lane.EndPass();
                carrier.Link.MarkDown(CloseWord.Abort(0, DownCause.Timeout));
            }
            else
            {
                Violation.Unless(carrier.Push(), "an empty ring is full");
            }
            lane.EndPass();
            return null;
        }
        var seen = new int[2];
        while (true)
        {
            Replay.Current.Checkpoint(1, loop, links, seen);
            while (loop.TryReceive(out var arrival))
            {
                if (arrival.Link is not { } link)
                    throw new Violation("an arrival names no link");
                var second = goesDown ? ReceivedKind.Down : ReceivedKind.Message;
                Violation.Unless(
                    arrival.Kind == (seen[link.Number]++ == 0 ? ReceivedKind.Up : second),
                    "Up and what follows it changed places"
                );
                Replay.Current.Checkpoint(2, loop, links, seen);
            }
            if (seen is [2, 2])
                return null;
            loop.Bell.Park(-1);
        }
    }
}

// What the client said lies in a plain field, written before Up. The loop may see Up by the mark of the address before it.
sealed class HelloBehindUp : BoundaryScenario
{
    PeerAddress address = new(default);
    Cell hello;

    protected override bool AreKnown => false;
    protected override int Blocks => 0;

    protected override void AddCells()
    {
        Model.Register(address = new(default));
        hello = default;
        Model.NamePlain(ref hello, "hello", 0);
    }

    protected override object? Run(int thread)
    {
        if (thread == 1)
        {
            Carriers[0].Link.SetAddress(address);
            Lane.EndPass();
            Model.PlainSet(ref hello, 7);
            Carriers[0].Link.MarkUp();
            Lane.EndPass();
            return null;
        }
        return ReceiveUntil(() => Links[0].IsUp && HasHello(), new LoopResult());
    }

    bool HasHello()
    {
        Violation.Unless(Model.PlainGet(ref hello) == 7, "Up without the hello");
        return true;
    }
}
