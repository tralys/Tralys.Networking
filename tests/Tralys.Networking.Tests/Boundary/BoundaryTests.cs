using Tralys.Networking.Tests.Boundary.Checker;

namespace Tralys.Networking.Tests.Boundary;

public class BoundaryTests
{
    sealed record Fault(string Scenario, params Edit[] Edits);

    const string LoopSide = "Boundary/LoopSide.cs";
    const string Lane = "Boundary/Lane.cs";
    const string WorkerLink = "Boundary/WorkerLink.cs";
    const string Doorbell = "Boundary/Doorbell.cs";
    const string Link = "Boundary/Link.cs";

    const string Uncount =
        "        if (link.Ending >= LinkEnding.Doomed)\n            condemned--;\n";

    static readonly Dictionary<string, Fault> faults = new()
    {
        ["a block is returned once released reaches its end"] = new(
            "stream-at-once",
            new Edit(LoopSide, "link.HeadEnd < released", "link.HeadEnd <= released")
        ),
        ["an append looks only at the loop's own close"] = new(
            "close-between",
            new Edit(LoopSide, "if (HeardClose(link))", "if (false)")
        ),
        ["an abort cannot overtake a drain"] = new(
            "close-escalate",
            new Edit(Link, "if (!word.IsAbort || was.IsAbort)", "if (true)")
        ),
        ["a close does not ring"] = new(
            "close-escalate",
            new Edit(
                Link,
                """
                was.Escalate().Value, was.Value);
                        }
                        Lane.Bell.Ring();
                """,
                """
                was.Escalate().Value, was.Value);
                        }
                """
            )
        ),
        ["the loop publishes after its close request"] = new(
            "stream",
            new Edit(
                LoopSide,
                """
                        if (!word.IsAbort)
                            Publish(link);
                        link.RequestClose(word);
                """,
                """
                        link.RequestClose(word);
                        if (!word.IsAbort)
                            Publish(link);
                """
            )
        ),
        ["the worker reads published before the close"] = new(
            "stream",
            new Edit(
                WorkerLink,
                "        Close = new CloseWord(TMemory.Read(ref Link.FromAnyone.Close));",
                """
                        var early = TMemory.Read(ref Link.FromLoop.Published);
                        Close = new CloseWord(TMemory.Read(ref Link.FromAnyone.Close));
                """
            ),
            new Edit(
                WorkerLink,
                "Published = TMemory.Read(ref Link.FromLoop.Published);",
                "Published = early;"
            )
        ),
        ["a block is taken back once it is sent, not acknowledged"] = new(
            "stream",
            new Edit(
                LoopSide,
                "var released = TMemory.Read(ref link.FromWorker.Released);",
                "var released = TMemory.Read(ref link.FromWorker.Sent);"
            )
        ),
        ["the worker keeps to a block whose bytes are all acknowledged"] = new(
            "stream",
            new Edit(WorkerLink, "            oldest.Leave(upTo);", "            _ = upTo;")
        ),
        ["the end is not fixed at the first look"] = new(
            "close-both",
            new Edit(WorkerLink, "if (End is not null)", "if (false)")
        ),
        ["the worker reads Next as soon as a block is used up"] = new(
            "stream",
            new Edit(
                WorkerLink,
                "            offset += length;",
                """
                            offset += length;
                            if (offset - at.Start == TMemory.BlockSize)
                                at.Seek(offset);
                """
            )
        ),
        ["the worker gives blocks back"] = new(
            "close-both",
            new Edit(
                WorkerLink,
                "        IsDown = true;",
                """
                        IsDown = true;
                        if (oldest.Block is { } freed)
                            TMemory.Put(freed, 0, [0, 0]);
                """
            )
        ),
        ["Down's cause is written after its mark"] = new(
            "short-lived",
            new Edit(
                WorkerLink,
                """
                        TMemory.PlainSet(ref Link.FromWorker.DownWhy, why.Value);
                        TMemory.Write(ref Link.FromWorker.DownAfter, Link.Lane.Pushed + 1);
                """,
                """
                        TMemory.Write(ref Link.FromWorker.DownAfter, Link.Lane.Pushed + 1);
                        TMemory.PlainSet(ref Link.FromWorker.DownWhy, why.Value);
                """
            )
        ),
        ["a history ends after Down's mark"] = new(
            "short-lived",
            new Edit(WorkerLink, "        History.End<TMemory>();\n", ""),
            new Edit(
                WorkerLink,
                "Link.Lane.Pushed + 1);\n",
                "Link.Lane.Pushed + 1);\n        History.End<TMemory>();\n"
            )
        ),
        ["a message of a link that is behind is dropped"] = new(
            "behind-odd",
            new Edit(
                LoopSide,
                """
                        held = lane;
                        return true;
                """,
                """
                        held = lane;
                        if (arrival.Link is { IsBehind: true })
                        {
                            held = null;
                            lane.FreeSlot();
                            arrival = default;
                            return false;
                        }
                        return true;
                """
            )
        ),
        ["a history is handed over after Down's mark"] = new(
            "short-lived",
            new Edit(WorkerLink, "        TMemory.PlainSet(ref Link.History, History);\n", ""),
            new Edit(
                WorkerLink,
                "Link.Lane.Pushed + 1);\n",
                "Link.Lane.Pushed + 1);\n        TMemory.PlainSet(ref Link.History, History);\n"
            )
        ),
        ["a throw marks Down a second time"] = new(
            "worker-throws",
            new Edit(WorkerLink, "if (IsDown)", "if (false)")
        ),
        ["the loop hears that lag changed, not what it is"] = new(
            "behind",
            new Edit(
                WorkerLink,
                "TMemory.Write(ref Link.FromWorker.Health, health);",
                "TMemory.Write(ref Link.FromWorker.Health, health | BehindBit);"
            )
        ),
        ["a move is marked before its address is written"] = new(
            "silent-and-moved",
            new Edit(
                WorkerLink,
                """
                        TMemory.Write(ref Link.Address, address);
                        Link.Lane.Mark(Link);
                """,
                """
                        Link.Lane.Mark(Link);
                        TMemory.Write(ref Link.Address, address);
                """
            )
        ),
        ["Down does not wait for the messages before it"] = new(
            "ring-one",
            new Edit(LoopSide, "lane.Taken >= ended.DownPosition", "true")
        ),
        ["the loop reads the marks before the ring's tail"] = new(
            "ring-one",
            new Edit(
                LoopSide,
                """
                        var pushed = lane.SeePushed();
                        lane.TakeMarks();
                """,
                """
                        lane.TakeMarks();
                        var pushed = lane.SeePushed();
                """
            )
        ),
        ["a slot is free as soon as its message is handed out"] = new(
            "ring-two",
            new Edit(LoopSide, "        held = lane;", "        lane.FreeSlot();")
        ),
        ["freeing a slot does not ring a waiting worker"] = new(
            "ring-one",
            new Edit(Lane, "if (TMemory.Read(ref slow.Hungry) != 0)", "if (false)")
        ),
        ["a message that fits calls off the ring another waits for"] = new(
            "held-beside-another",
            new Edit(
                Lane,
                "        reserved = Place(",
                "        BeginPass();\n        reserved = Place("
            )
        ),
        ["an Up is lost when the Down after it is seen first"] = new(
            "dial",
            new Edit(
                LoopSide,
                """
                        var downAfter = TMemory.Read(ref link.FromWorker.DownAfter);
                        var health = TMemory.Read(ref link.FromWorker.Health);
                """,
                """
                        var health = TMemory.Read(ref link.FromWorker.Health);
                        var downAfter = TMemory.Read(ref link.FromWorker.DownAfter);
                """
            )
        ),
        ["a mark is cleared after the state is read"] = new(
            "behind",
            new Edit(Lane, "            TMemory.Swap(ref link.FromWorker.IsMarked, 0);\n", ""),
            new Edit(
                Lane,
                "            link.IsDue = false;",
                """
                        {
                            link.IsDue = false;
                            TMemory.Swap(ref link.FromWorker.IsMarked, 0);
                        }
                """
            )
        ),
        ["the next mark is read after this one is cleared"] = new(
            "ring-timeouts",
            new Edit(
                Lane,
                """
                            var next = TMemory.PlainGet(ref link.NextMarked);
                            TMemory.PlainSet(ref link.NextMarked, null);
                            TMemory.Swap(ref link.FromWorker.IsMarked, 0);
                """,
                """
                            TMemory.Swap(ref link.FromWorker.IsMarked, 0);
                            var next = TMemory.PlainGet(ref link.NextMarked);
                """
            )
        ),
        ["a flush rings before it publishes"] = new(
            "flush-rest",
            new Edit(
                LoopSide,
                """
                        foreach (var link in dirty)
                            rings |= Publish(link);
                """,
                """
                        foreach (var link in dirty)
                        {
                            link.Lane.Bell.Ring();
                            Publish(link);
                        }
                """
            )
        ),
        ["a flush of one link names no lane to ring"] = new(
            "flush-some-rest",
            new Edit(LoopSide, "        return rings;", "        return 0;")
        ),
        ["the bell is taken with a plain write"] = new(
            "bell",
            new Edit(
                Doorbell,
                "return TMemory.Exchange(ref state, Idle) == Rung;",
                "TMemory.Write(ref state, Idle);\n        return true;"
            )
        ),
        ["a wake-up takes the place of a ring"] = new(
            "looks-when-rung",
            new Edit(Doorbell, "was == Rung ? Rung : Woken", "Woken")
        ),
        ["a wake-up that finds the bell rung writes nothing"] = new(
            "bell-woken",
            new Edit(
                Doorbell,
                "            var seen =",
                "            if (was is Rung or Woken)\n                return;\n            var seen ="
            )
        ),
        ["a wake-up stays on the bell"] = new(
            "rests-after-wake",
            new Edit(Doorbell, "is not (Rung or Woken))", "is not Rung)")
        ),
        ["a wake-up does not wake"] = new(
            "bell-woken",
            new Edit(
                Doorbell,
                "        if (was == Parked)\n            TMemory.Post(signal);\n    }\n\n    // Taken",
                "    }\n\n    // Taken"
            )
        ),
        ["a pass that nobody rang for calls off the ring a message waits for"] = new(
            "looks-when-rung",
            new Edit(
                Lane,
                "        if (!Bell.Take())\n            return false;\n",
                "        var hasRung = Bell.Take();\n"
            ),
            new Edit(
                Lane,
                "            TMemory.Write(ref slow.Hungry, 0);\n        }\n        return true;",
                "            TMemory.Write(ref slow.Hungry, 0);\n        }\n        return hasRung;"
            )
        ),
        ["a wait that timed out leaves the bell parked"] = new(
            "bell-timeout",
            new Edit(
                Doorbell,
                "        }\n        TMemory.CompareExchange(ref state, Idle, Parked);\n",
                "        }\n"
            )
        ),
        ["room is counted from what is acknowledged"] = new(
            "room",
            new Edit(
                Link,
                "var sent = TMemory.Read(ref FromWorker.Sent);",
                "var sent = TMemory.Read(ref FromWorker.Released);"
            )
        ),
        ["Admit does not ring"] = new(
            "admit-window",
            new Edit(
                Link,
                """
                        TMemory.Write(ref FromAnyone.Admitted, 1);
                        Lane.Bell.Ring();
                """,
                "        TMemory.Write(ref FromAnyone.Admitted, 1);"
            )
        ),
        ["BeginDrain does not ring"] = new(
            "drain",
            new Edit(
                Lane,
                """
                        TMemory.Write(ref slow.Drain, word.Value);
                        Bell.Ring();
                """,
                "        TMemory.Write(ref slow.Drain, word.Value);"
            )
        ),
        ["drained means the loop knows no open connection"] = new(
            "drain",
            new Edit(LoopSide, "if (!lane.IsEmptied)", "if (false)")
        ),
        ["drained reads the marks before the worker's word"] = new(
            "drain",
            new Edit(Lane, "TMemory.Read(ref slow.Drained) != 0\n        && due", "due"),
            new Edit(
                Lane,
                "&& SeePushed() == Taken;",
                "&& SeePushed() == Taken\n        && TMemory.Read(ref slow.Drained) != 0;"
            )
        ),
        ["Dispose cleans up beside a running worker"] = new(
            "dispose",
            new Edit(
                Lane,
                "TMemory.Exchange(ref slow.Life, Disposed) == 0",
                "TMemory.Exchange(ref slow.Life, Disposed) >= 0"
            )
        ),
        ["a worker that leaves for good opens the lane again"] = new(
            "dispose",
            new Edit(
                Lane,
                "TMemory.CompareExchange(ref slow.Life, 0, Running) != Running",
                "TMemory.Exchange(ref slow.Life, 0) != Running"
            )
        ),
        ["a worker that is not let in takes the mark of the dispose away"] = new(
            "dispose",
            new Edit(
                Lane,
                "TMemory.CompareExchange(ref slow.Life, Running, 0) == 0",
                "TMemory.Exchange(ref slow.Life, Running) == 0"
            )
        ),
        ["a dispose does not ring"] = new(
            "dispose",
            new Edit(
                Lane,
                "        Bell.Ring();\n        return wasIdle;",
                "        return wasIdle;"
            )
        ),
        ["a closing queue still counts against the budget"] = new(
            "budget",
            new Edit(LoopSide, "condemned += link.Held;", "condemned += 0;"),
            new Edit(LoopSide, Uncount, "")
        ),
        ["a drain takes back an abort"] = new(
            "budget-twice",
            new Edit(LoopSide, "        if (link.Ending >= to)\n            return;\n", "")
        ),
        ["the budget counts a closing queue's blocks twice"] = new(
            "budget-twice",
            new Edit(LoopSide, Uncount, "")
        ),
        ["the budget is judged before taking acknowledged blocks back"] = new(
            "budget-on-paper",
            new Edit(LoopSide, "            Reclaim(other);\n", "")
        ),
        ["room is made for a queue that another thread closed meanwhile"] = new(
            "budget-closed",
            new Edit(
                LoopSide,
                "        if (link.Ending != LinkEnding.Open)\n            return false;\n        // When all",
                "        // When all"
            )
        ),
        ["blocks are settled one by one while copying"] = new(
            "budget-twice",
            new Edit(
                LoopSide,
                "        if (!SettleBlocks(link, length))\n            return false;\n",
                ""
            ),
            new Edit(
                LoopSide,
                "        var block = pool.Rent();",
                "        SettleBlocks(link, 1);\n        var block = pool.Rent();"
            ),
            new Edit(
                LoopSide,
                "        Copy(link, body);\n        return true;",
                "        Copy(link, body);\n        return link.Ending == LinkEnding.Open;"
            )
        ),
    };

    public static IEnumerable<string> ScenarioNames() => Scenarios.All.Keys;

    public static IEnumerable<string> FaultNames() => faults.Keys;

    [Test]
    [MethodDataSource(nameof(ScenarioNames))]
    [DisplayName("Boundary: every order x64 allows holds in $scenario")]
    public async Task HoldsOnX64(string scenario)
    {
        var outcome = Explorer.Run(Scenarios.All[scenario](), Machine.X64);
        await Assert.That(outcome.Error).IsNull().Because(outcome.ToString());
    }

    [Test]
    [MethodDataSource(nameof(ScenarioNames))]
    [DisplayName("Boundary: every order .NET allows holds in $scenario")]
    public async Task HoldsInDotNetsModel(string scenario)
    {
        var outcome = Explorer.Run(Scenarios.All[scenario](), Machine.DotNet);
        await Assert.That(outcome.Error).IsNull().Because(outcome.ToString());
    }

    [Test]
    [MethodDataSource(nameof(FaultNames))]
    [DisplayName("Boundary: it is caught when $fault")]
    public async Task CatchesFault(string fault)
    {
        var (scenario, edits) = faults[fault];
        var error = Mutant.Run(
            edits,
            typeof(Scenarios).FullName ?? "",
            nameof(Scenarios.ErrorOn),
            scenario,
            true
        );
        await Assert.That(error).IsNotNull();
    }

    [Test]
    [DisplayName("Boundary: $scenario needs the ordering of each $kind of $cell")]
    [Arguments("stream-at-once", "Load", "close0")]
    [Arguments("room", "Load", "published0")]
    [Arguments("room", "Store", "published0")]
    [Arguments("budget", "Store", "released0")]
    [Arguments("budget", "Load", "released0")]
    [Arguments("admit", "Store", "downAfter0")]
    [Arguments("admit", "Load", "downAfter0")]
    [Arguments("ring-arrivals", "Load", "freed0")]
    [Arguments("ring-arrivals", "Store", "freed0")]
    [Arguments("ring-arrivals", "Load", "pushed0")]
    [Arguments("ring-arrivals", "Store", "pushed0")]
    [Arguments("ring-arrivals", "Fence", "")]
    [Arguments("hello-behind-up", "Store", "health0")]
    [Arguments("hello-behind-up", "Load", "health0")]
    public async Task NeedsOrdering(string scenario, string kind, string cell)
    {
        var weakened = Explorer.Run(
            Scenarios.All[scenario](),
            Machine.DotNet,
            new Weakening(Enum.Parse<OpKind>(kind), cell)
        );
        await Assert.That(weakened.Error).IsNotNull();
    }
}
