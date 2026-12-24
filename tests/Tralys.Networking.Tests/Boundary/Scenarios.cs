using Tralys.Networking.Tests.Boundary.Checker;
using static Tralys.Networking.Tests.Boundary.Step;

namespace Tralys.Networking.Tests.Boundary;

static class Scenarios
{
    public static readonly Dictionary<string, Func<Scenario>> All = new()
    {
        ["stream"] = () =>
            new Sending([2, 2, 2], [true, true, false], ackChoices: 2, resends: true),
        ["stream-at-once"] = () => new Sending([2, 1, 2, 1], [true, false, true, false]),
        ["stream-two"] = () => new Sending([2, 1, 1, 2], [true, true, true, true], links: 2),
        ["worker-throws"] = () => new Sending([2, 1, 1], [true, true, true], links: 2, throws: 1),
        ["close-both"] = () => new CloseRace(CloseRaceKind.Both),
        ["close-between"] = () => new CloseRace(CloseRaceKind.Between),
        ["close-escalate"] = () => new CloseRace(CloseRaceKind.Escalate),
        ["flush-rest"] = () => new FlushThenRest(endsInSome: false),
        ["flush-some-rest"] = () => new FlushThenRest(endsInSome: true),
        ["room"] = () => new RoomOpens(),
        ["ring-one"] = () =>
            new Receiving([
                (Up, 0),
                (Message, 0),
                (Up, 1),
                (Message, 1),
                (Message, 0),
                (Down, 0),
                (Down, 1),
            ]),
        ["ring-two"] = () =>
            new Receiving(
                [
                    (Up, 0),
                    (Message, 0),
                    (Message, 0),
                    (Up, 1),
                    (Message, 1),
                    (Down, 0),
                    (Message, 1),
                    (Down, 1),
                ],
                slots: 2
            ),
        ["ring-timeouts"] = () =>
            new Receiving([
                (Up, 0),
                (Message, 0),
                (Up, 1),
                (Up, 2),
                (Down, 0),
                (Down, 1),
                (Down, 2),
            ]),
        ["ring-arrivals"] = () =>
            new Receiving(
                [(Up, 0), (Message, 0), (Message, 0), (Message, 0), (Down, 0)],
                isOneAPass: true
            ),
        ["short-lived"] = () => new Receiving([(Up, 0), (Down, 0), (Up, 1), (Down, 1)]),
        ["lag-then-down"] = () =>
            new Receiving(
                [(Up, 0), (Behind, 0), (Down, 0), (Up, 1), (Behind, 1), (CaughtUp, 1), (Down, 1)],
                isOneAPass: true
            ),
        ["behind"] = () =>
            new Receiving(
                [(Up, 0), (Behind, 0), (CaughtUp, 0), (Behind, 0), (CaughtUp, 0)],
                rests: true
            ),
        ["behind-odd"] = () =>
            new Receiving(
                [(Up, 0), (Behind, 0), (Message, 0), (CaughtUp, 0), (Behind, 0), (Message, 0)],
                rests: true
            ),
        ["silent-and-moved"] = () =>
            new Receiving([(Up, 0), (Silent, 0), (Behind, 0), (Heard, 0), (Move, 0)], rests: true),
        ["hello-behind-up"] = () => new HelloBehindUp(),
        ["held-beside-another"] = () => new HeldBesideAnother(),
        ["failed-dial"] = () => new Dial(succeeds: false),
        ["dial"] = () => new Dial(succeeds: true),
        ["both-ways-drain"] = () => new BothWays(isAbort: false),
        ["both-ways-abort"] = () => new BothWays(isAbort: true),
        ["two-workers"] = () => new TwoWorkers(goesDown: false),
        ["two-workers-down"] = () => new TwoWorkers(goesDown: true),
        ["bell"] = () => new DoorbellAlone(timeouts: 0),
        ["bell-timeout"] = () => new DoorbellAlone(timeouts: 2),
        ["bell-woken"] = () => new DoorbellAlone(timeouts: 1, wakes: true),
        ["rests-after-wake"] = () => new RestsAfterWake(),
        ["looks-when-rung"] = () => new LooksWhenRung(),
        ["drain"] = () => new DrainWhileAccepting(),
        ["dispose"] = () => new DisposeRace(),
        ["admit"] = () => new AdmitRace(waitsForAdmit: false),
        ["admit-window"] = () => new AdmitRace(waitsForAdmit: true),
        ["budget"] = () => new SharedBudget(BudgetKind.OneOver),
        ["budget-twice"] = () => new SharedBudget(BudgetKind.TwiceOver),
        ["budget-on-paper"] = () => new SharedBudget(BudgetKind.OnlyOnPaper),
        ["budget-closed"] = () => new ClosedAtTheLimit(),
    };

    public static string? ErrorOn(string scenario, bool isDotNet) =>
        Explorer.Run(All[scenario](), isDotNet ? Machine.DotNet : Machine.X64).Error;
}
