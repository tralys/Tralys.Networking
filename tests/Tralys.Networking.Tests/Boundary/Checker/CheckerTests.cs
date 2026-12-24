using Tralys.Networking.Boundary;

namespace Tralys.Networking.Tests.Boundary.Checker;

public class CheckerTests
{
    sealed class Litmus(int threads, Func<Cell[], Cell[], int, long> body) : Scenario
    {
        public override string[] Threads { get; } =
        [.. Enumerable.Range(0, threads).Select(thread => $"T{thread}")];

        public override bool KeepsEndings => true;

        public override object? Body(int thread)
        {
            var shared = new Cell[3];
            var plain = new Cell[2];
            for (var i = 0; i < shared.Length; i++)
                Model.Name(ref shared[i], "shared", i, 0);
            for (var i = 0; i < plain.Length; i++)
                Model.NamePlain(ref plain[i], "plain", i);
            return body(shared, plain, thread);
        }
    }

    static readonly Dictionary<string, (Scenario Case, string Weird)> cases = new()
    {
        ["store, then read the other's"] = (
            new Litmus(
                2,
                (x, _, t) =>
                {
                    Model.Write(ref x[t], 1);
                    return Model.Read(ref x[1 - t]);
                }
            ),
            "0,0"
        ),
        ["the same with a fence between"] = (
            new Litmus(
                2,
                (x, _, t) =>
                {
                    Model.Write(ref x[t], 1);
                    Model.Fence();
                    return Model.Read(ref x[1 - t]);
                }
            ),
            "0,0"
        ),
        ["the same with a fence on one side"] = (
            new Litmus(
                2,
                (x, _, t) =>
                {
                    Model.Write(ref x[t], 1);
                    if (t == 0)
                        Model.Fence();
                    return Model.Read(ref x[1 - t]);
                }
            ),
            "0,0"
        ),
        ["the same with an exchange as the store"] = (
            new Litmus(
                2,
                (x, _, t) =>
                {
                    Model.Swap(ref x[t], 1);
                    return Model.Read(ref x[1 - t]);
                }
            ),
            "0,0"
        ),
        ["the same with a lost compare-exchange between"] = (
            new Litmus(
                2,
                (x, _, t) =>
                {
                    Model.Write(ref x[t], 1);
                    Model.CompareExchange(ref x[2], 1, 5);
                    return Model.Read(ref x[1 - t]);
                }
            ),
            "0,0"
        ),
        ["a flag seen before what it announces"] = (
            new Litmus(
                2,
                (x, _, t) =>
                {
                    if (t == 0)
                    {
                        Model.Write(ref x[0], 1);
                        Model.Write(ref x[1], 1);
                        return 0;
                    }
                    var flag = Model.Read(ref x[1]);
                    return (flag * 10) + Model.Read(ref x[0]);
                }
            ),
            "0,10"
        ),
        ["one location going back in time"] = (
            new Litmus(
                2,
                (x, _, t) =>
                {
                    if (t == 0)
                    {
                        Model.Write(ref x[0], 1);
                        Model.Write(ref x[0], 2);
                        return 0;
                    }
                    var first = Model.Read(ref x[0]);
                    return (first * 10) + Model.Read(ref x[0]);
                }
            ),
            "0,21"
        ),
        ["a value passed on before it is written"] = (
            new Litmus(
                3,
                (x, _, t) =>
                {
                    if (t == 0)
                    {
                        Model.Write(ref x[0], 1);
                        return 0;
                    }
                    var from = Model.Read(ref x[t == 1 ? 0 : 1]);
                    if (t == 1)
                    {
                        Model.Write(ref x[1], from);
                        return 0;
                    }
                    return (from * 10) + Model.Read(ref x[0]);
                }
            ),
            "0,0,10"
        ),
        ["two threads each overwriting the other"] = (
            new Litmus(
                2,
                (x, _, t) =>
                {
                    Model.Write(ref x[t], 1);
                    Model.Write(ref x[1 - t], 2);
                    Model.Fence();
                    return Model.Read(ref x[1 - t]);
                }
            ),
            "1,1"
        ),
        ["a branch only a late store opens"] = (
            new Litmus(
                2,
                (x, _, t) =>
                {
                    Model.Write(ref x[t], 1);
                    if (t == 0)
                    {
                        if (Model.Read(ref x[1]) == 0)
                            Model.Write(ref x[0], 2);
                        return Model.Read(ref x[2]);
                    }
                    if (Model.Read(ref x[0]) == 0 && Model.Read(ref x[0]) == 2)
                        Model.Write(ref x[2], 1);
                    return 0;
                }
            ),
            "1,0"
        ),
        ["its own store read back before the other sees it"] = (
            new Litmus(
                2,
                (x, _, t) =>
                {
                    Model.Write(ref x[t], 1);
                    return (Model.Read(ref x[t]) * 10) + Model.Read(ref x[1 - t]);
                }
            ),
            "10,10"
        ),
        ["store and post, then read the other's"] = (
            new Litmus(
                2,
                (x, _, t) =>
                {
                    Signal[] signals = [new(), new()];
                    for (var i = 0; i < signals.Length; i++)
                        Model.Name(signals[i], "own", i);
                    Model.Write(ref x[t], 1);
                    Model.Post(signals[t]);
                    return Model.Read(ref x[1 - t]);
                }
            ),
            "0,0"
        ),
    };

    static readonly Scenario announced = new Litmus(
        2,
        (x, p, t) =>
        {
            if (t == 0)
            {
                Model.PlainSet(ref p[0], 1);
                Model.Write(ref x[1], 1);
                return 0;
            }
            return Model.Read(ref x[1]) == 0 ? 9 : Model.PlainGet(ref p[0]);
        }
    );

    [Test]
    [DisplayName("Litmus: $name, on x64 $onX64, in .NET's model $inDotNet")]
    [Arguments("store, then read the other's", true, true)]
    [Arguments("the same with a fence between", false, false)]
    [Arguments("the same with a fence on one side", true, true)]
    [Arguments("the same with an exchange as the store", false, false)]
    [Arguments("the same with a lost compare-exchange between", false, true)]
    [Arguments("a flag seen before what it announces", false, false)]
    [Arguments("one location going back in time", false, false)]
    [Arguments("a value passed on before it is written", false, false)]
    [Arguments("two threads each overwriting the other", false, true)]
    [Arguments("a branch only a late store opens", true, true)]
    [Arguments("its own store read back before the other sees it", true, true)]
    [Arguments("store and post, then read the other's", false, true)]
    public async Task Permits(string name, bool onX64, bool inDotNet)
    {
        var (scenario, weird) = cases[name];
        var x64 = Explorer.Run(scenario, Machine.X64);
        var dotNet = Explorer.Run(scenario, Machine.DotNet);

        await Assert.That(x64.Error ?? dotNet.Error).IsNull();
        await Assert.That(x64.Endings.Contains(weird)).IsEqualTo(onX64);
        await Assert.That(dotNet.Endings.Contains(weird)).IsEqualTo(inDotNet);
    }

    [Test]
    [DisplayName("Litmus: plain data behind a flag is safe, and a race once the flag is plain")]
    public async Task Races()
    {
        var safe = Explorer.Run(announced, Machine.DotNet);
        var raced = Explorer.Run(announced, Machine.DotNet, new Weakening(OpKind.Store, "shared1"));

        await Assert.That(safe.Error).IsNull();
        await Assert.That(raced.Error ?? "").StartsWith("RACE");
    }

    [Test]
    [DisplayName("Litmus: a loop that waits for a value nobody writes is caught, in $machine")]
    [Arguments(nameof(Machine.X64), 2, "LIVELOCK")]
    [Arguments(nameof(Machine.DotNet), 2, "LIVELOCK")]
    [Arguments(nameof(Machine.X64), 0, "T0: one call never returns")]
    [Arguments(nameof(Machine.DotNet), 0, "T0: one call never returns")]
    public async Task Endless(string machine, int written, string error)
    {
        var endless = new Litmus(
            2,
            (x, _, t) =>
            {
                while (t == 0 && Model.Read(ref x[0]) != 1)
                    Replay.Current.Checkpoint(0);
                if (t == 1 && written > 0)
                    Model.Write(ref x[0], written);
                return 0;
            }
        );
        var outcome = Explorer.Run(endless, Enum.Parse<Machine>(machine));

        await Assert.That(outcome.Error ?? "").StartsWith(error);
    }
}
