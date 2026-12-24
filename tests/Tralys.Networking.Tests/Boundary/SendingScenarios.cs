using Tralys.Networking.Boundary;
using Tralys.Networking.Tests.Boundary.Checker;

namespace Tralys.Networking.Tests.Boundary;

sealed class Sending(
    int[] sizes,
    bool[] flushes,
    int links = 1,
    int ackChoices = 1,
    bool resends = false,
    int throws = 0
) : BoundaryScenario
{
    const uint Reason = 1;

    protected override int LinkCount => links;

    sealed class Fault : Exception;

    protected override object Run(int thread) => thread == 0 ? RunLoop() : RunWorker();

    LoopResult RunLoop()
    {
        var result = new LoopResult();
        for (var i = 0; i < sizes.Length; i++)
        {
            var link = Links[i % links];
            Checkpoint(i, result);
            Violation.Unless(
                Append(link, sizes[i]) || throws > 0,
                "an append on an open connection was refused"
            );
            if (!flushes[i])
                continue;
            if (i % 2 == 0)
                Loop.Flush();
            else
                Loop.Ring(Loop.Flush(link));
        }
        foreach (var link in Links)
        {
            Loop.Close(link, CloseWord.Drain(Reason));
            Violation.Unless(!Append(link, 1), "an append after the loop's own close");
        }
        ReceiveUntil(() => result.Downs == links, result);
        result.Accepted = Links.Sum(link => link.Appended);
        return result;
    }

    WorkerResult RunWorker()
    {
        var throwsLeft = throws;
        while (true)
        {
            Checkpoint(0, throwsLeft);
            Lane.BeginPass();
            var hasMoved = false;
            foreach (var carrier in Carriers)
            {
                if (carrier.Link.IsDown)
                    continue;
                try
                {
                    carrier.Link.Look();
                    MayThrow();
                    hasMoved |= carrier.SendAll();
                    MayThrow();
                    hasMoved |= carrier.Acknowledge(ackChoices, resends);
                    MayThrow();
                    if (!carrier.IsAllAcknowledged)
                        continue;
                    carrier.Link.MarkDown(carrier.Link.Close);
                    MayThrow();
                }
                catch (Fault)
                {
                    carrier.Link.MarkDown(CloseWord.Abort(0, DownCause.Fault));
                    hasMoved = true;
                }
            }
            Lane.EndPass();
            if (Array.TrueForAll(Carriers, carrier => carrier.Link.IsDown))
                return new WorkerResult { Sent = Carriers.Sum(carrier => carrier.Sent) };
            if (!hasMoved)
                Lane.Bell.Park(-1);
        }

        void MayThrow()
        {
            if (throwsLeft == 0 || Model.Choose(2) == 0)
                return;
            throwsLeft--;
            throw new Fault();
        }
    }

    public override string? Final(object?[] results, Func<string, long> memory)
    {
        if (results is not [LoopResult loop, WorkerResult worker])
            return "no results";
        if (loop.Rented != 0)
            return $"LEAK: {loop.Rented} blocks still rented after Down";
        return throws == 0 && worker.Sent != loop.Accepted
            ? $"LOST: {loop.Accepted} bytes accepted, {worker.Sent} sent, and the close was a drain"
            : null;
    }
}

enum CloseRaceKind
{
    Both,

    Between,

    Escalate,
}

sealed class CloseRace(CloseRaceKind kind) : BoundaryScenario
{
    const uint LoopReason = 1;
    const uint OtherReason = 2;

    Signal goAhead = new();
    Signal closed = new();

    public override string[] Threads => ["loop", "worker", "other"];

    protected override void AddCells()
    {
        goAhead = new Signal();
        closed = new Signal();
        Model.Name(goAhead, "goAhead", 0);
        Model.Name(closed, "closed", 0);
    }

    protected override object? Run(int thread) =>
        thread switch
        {
            0 => RunLoop(),
            1 => RunWorker(),
            _ => RunOther(),
        };

    LoopResult RunLoop()
    {
        var link = Links[0];
        var result = new LoopResult();
        switch (kind)
        {
            case CloseRaceKind.Both:
                AppendOne();
                Loop.Flush();
                AppendOne();
                Loop.Close(link, CloseWord.Drain(LoopReason));
                break;
            case CloseRaceKind.Between:
                AppendOne();
                Loop.Flush();
                result.FlushedBeforeClose = 1;
                Model.Post(goAhead);
                AppendOne();
                Loop.Flush();
                Model.Wait(closed, -1);
                Violation.Unless(
                    !Append(link, 1),
                    "SILENT LOSS: an append was accepted after another thread's close had returned"
                );
                break;
            default:
                AppendOne();
                Loop.Close(link, CloseWord.Drain(LoopReason));
                break;
        }
        return ReceiveUntil(() => result.Downs == 1, result);

        void AppendOne() => result.Accepted += Append(link, 1) ? 1 : 0;
    }

    object? RunOther()
    {
        if (kind == CloseRaceKind.Between)
            Model.Wait(goAhead, -1);
        var isAbort =
            kind == CloseRaceKind.Escalate || (kind == CloseRaceKind.Both && Model.Choose(2) == 1);
        Links[0]
            .RequestClose(isAbort ? CloseWord.Abort(OtherReason) : CloseWord.Drain(OtherReason));
        if (kind == CloseRaceKind.Between)
            Model.Post(closed);
        return null;
    }

    WorkerResult RunWorker()
    {
        var carrier = Carriers[0];
        var link = carrier.Link;
        var isAnswered = kind != CloseRaceKind.Escalate;
        var isCloseSent = false;
        while (!link.IsDown)
        {
            Checkpoint(0, isCloseSent);
            Lane.BeginPass();
            link.Look();
            var hasMoved = false;
            if (link.Close.IsAbort)
            {
                link.MarkDown(link.Close);
            }
            else
            {
                hasMoved = carrier.SendAll();
                Violation.Unless(
                    !(isCloseSent && hasMoved),
                    "bytes sent after the close that named the end"
                );
                if (isAnswered)
                    carrier.Acknowledge();
                if (isCloseSent && isAnswered)
                    link.MarkDown(link.Close);
                if (carrier.IsAllSent && !isCloseSent)
                    isCloseSent = hasMoved = true;
            }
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
            return "LEAK after Down";
        if (loop.Why.Reason != new CloseWord(memory("close0")).Reason)
            return "Down gives another reason than the first";
        if (loop.Why.IsAbort)
            return null;
        if (loop.Why.Reason == LoopReason && worker.Sent != loop.Accepted)
            return $"LOST: the loop's own drain left {loop.Accepted - worker.Sent} accepted bytes unsent";
        return worker.Sent < loop.FlushedBeforeClose
            ? "LOST: bytes flushed before the close were not sent"
            : null;
    }
}

sealed class FlushThenRest(bool endsInSome) : BoundaryScenario
{
    const int Total = 4;

    public override bool MayRest => true;
    protected override int LinkCount => 2;

    protected override object? Run(int thread)
    {
        if (thread == 0)
        {
            Append(Links[0], 1);
            Loop.Ring(Loop.Flush(Links[0]));
            Append(Links[0], 2);
            Append(Links[1], 1);
            Loop.Ring(Loop.Flush(Links[0]));
            if (endsInSome)
            {
                Loop.Ring(Loop.Flush(Links[1]));
                return null;
            }
            Loop.Flush();
            Loop.Flush();
            return null;
        }
        Replay.Current.Live = Carriers;
        while (true)
        {
            Checkpoint(0);
            Lane.BeginPass();
            var hasMoved = false;
            foreach (var carrier in Carriers)
            {
                carrier.Link.Look();
                hasMoved |= carrier.SendAll();
                carrier.Acknowledge();
            }
            if (!hasMoved)
                Lane.Bell.Park(-1);
        }
    }

    public override string? Rest(object?[] live, bool[] isDone) =>
        live[1] is Carrier[] carriers && carriers.Sum(carrier => carrier.Sent) == Total
            ? null
            : "LOST WAKE-UP: flushed bytes wait beside a parked worker";
}

sealed class RoomOpens : BoundaryScenario
{
    Signal allSent = new();

    protected override void AddCells()
    {
        allSent = new Signal();
        Model.Name(allSent, "allSent", 0);
    }

    protected override object? Run(int thread)
    {
        if (thread == 0)
        {
            Append(Links[0], 2);
            Loop.Flush();
            Violation.Unless(Links[0].Room > 0, "no room beside two bytes");
            Model.Wait(allSent, -1);
            Violation.Unless(
                Links[0].Room == int.MaxValue,
                "room stays shut although all was sent"
            );
            return null;
        }
        while (Carriers[0].Sent < 2)
        {
            Lane.BeginPass();
            Carriers[0].Link.Look();
            if (!Carriers[0].SendAll())
                Lane.Bell.Park(-1);
        }
        Model.Post(allSent);
        return null;
    }
}

enum BudgetKind
{
    OneOver,
    TwiceOver,
    OnlyOnPaper,
}

sealed class SharedBudget(BudgetKind kind) : BoundaryScenario
{
    Signal allAcknowledged = new();

    protected override int LinkCount => 3;
    protected override int Blocks => 6;
    protected override int BudgetBlocks => 3;

    protected override void AddCells()
    {
        allAcknowledged = new Signal();
        Model.Name(allAcknowledged, "allAcknowledged", 0);
    }

    protected override object? Run(int thread) => thread == 0 ? RunLoop() : RunWorker();

    LoopResult RunLoop()
    {
        var isOnPaper = kind == BudgetKind.OnlyOnPaper;
        Append(Links[0], 2);
        Append(Links[0], 2);
        Append(Links[1], 1);
        Loop.Flush();
        if (isOnPaper)
            Model.Wait(allAcknowledged, -1);
        Append(Links[2], 2);
        if (!isOnPaper)
            Append(Links[2], kind == BudgetKind.TwiceOver ? 3 : 1);
        Loop.Flush();
        Violation.Unless(
            kind == BudgetKind.TwiceOver || Loop.Evicted <= 1,
            $"CASCADE: one queue over the limit closed {Loop.Evicted} connections"
        );
        Violation.Unless(
            !isOnPaper || Loop.Evicted == 0,
            "a healthy connection was closed for bytes its peer had acknowledged"
        );
        foreach (var link in Links)
            Loop.Close(
                link,
                kind == BudgetKind.TwiceOver ? CloseWord.Drain(1) : CloseWord.Abort(1)
            );
        var result = new LoopResult();
        ReceiveUntil(() => result.Downs == Links.Length, result);
        Violation.Unless(
            result.Rented == 0 && Loop.BlocksCounted == 0,
            $"DRIFT: {result.Rented} blocks rented and {Loop.BlocksCounted} counted with nobody connected"
        );
        return result;
    }

    object? RunWorker()
    {
        var hasTold = false;
        while (true)
        {
            Checkpoint(0, hasTold);
            Lane.BeginPass();
            var hasMoved = false;
            foreach (var carrier in Carriers)
            {
                if (carrier.Link.IsDown)
                    continue;
                carrier.Link.Look();
                if (carrier.Link.Close.IsSet)
                {
                    carrier.Link.MarkDown(carrier.Link.Close);
                    continue;
                }
                hasMoved |= carrier.SendAll();
                hasMoved |= carrier.Acknowledge();
            }
            if (
                kind == BudgetKind.OnlyOnPaper
                && !hasTold
                && Carriers is [{ Sent: 4 }, { Sent: 1 }, _]
            )
            {
                hasTold = true;
                Model.Post(allAcknowledged);
            }
            Lane.EndPass();
            if (Array.TrueForAll(Carriers, carrier => carrier.Link.IsDown))
                return null;
            if (!hasMoved)
                Lane.Bell.Park(-1);
        }
    }
}

sealed class ClosedAtTheLimit : BoundaryScenario
{
    public override string[] Threads => ["loop", "other"];
    protected override int LinkCount => 2;
    protected override int Blocks => BudgetBlocks + 1;
    protected override int BudgetBlocks => 4;

    protected override object? Run(int thread)
    {
        var closing = Links[1];
        if (thread == 1)
        {
            closing.RequestClose(Model.Choose(2) == 0 ? CloseWord.Abort(1) : CloseWord.Drain(1));
            return null;
        }
        var own = Model.Choose(2);
        Append(Links[0], (BudgetBlocks - own) * Model.BlockSize);
        Append(closing, own * Model.BlockSize);
        Append(closing, 1);
        var held = Links.Where(link => link.Ending < LinkEnding.Doomed).Sum(link => link.Held);
        Violation.Unless(
            Loop.BlocksCounted == held,
            $"DRIFT: {Loop.BlocksCounted} blocks counted, {held} held by queues that count"
        );
        return null;
    }
}
