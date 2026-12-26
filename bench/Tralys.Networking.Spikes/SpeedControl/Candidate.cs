using Tralys.Networking.Spikes.Engine;

namespace Tralys.Networking.Spikes.SpeedControl;

sealed record Candidate(string Name, Func<Controller> Create)
{
    const long RateCap = 1 << 20;

    public static Candidate Plain { get; } = new("CUBIC", () => new Cubic(RateCap));

    public static Candidate Tcp { get; } = new("TCP", () => new Cubic(0));

    public static Candidate None { get; } = new("none", () => new Unlimited());

    public static Candidate Chosen { get; } = Kept("chosen", () => new LossAware());

    public static Candidate SixOfHundred { get; } =
        Kept("6 of 100", () => First(lost: 6, fade: 0, trips: 0, found: false, settled: false));

    public static Candidate[] All { get; } =
    [
        Plain,
        Kept("as written", () => new NearLowest(10, 0)),
        Kept("low of 2 s", () => new NearLowest(10, 2 * Clock.Second)),
        SixOfHundred,
        Kept("deaf", () => First(trips: 0, found: false, settled: false)),
        Kept("50 trips", () => First()),
        Kept("no trial", () => Rule()),
        Kept("12 lost", () => Rule(lost: 12)),
        Chosen,
        None,
    ];

    public static Candidate[] Sweep { get; } =
    [
        Plain,
        Kept("no trial", () => Rule()),
        Kept("3 lost", () => Rule(lost: 3)),
        Kept("4 lost", () => Rule(lost: 4)),
        Kept("6 lost", () => Rule(lost: 6)),
        Kept("7 lost", () => Rule(lost: 7)),
        Kept("fade 50 ms", () => Rule(fade: 50)),
        Kept("fade 150 ms", () => Rule(fade: 150)),
        Kept("fade 200 ms", () => Rule(fade: 200)),
        Kept("hold 1 s", () => Rule(hold: 1)),
        Kept("hold 5 s", () => Rule(hold: 5)),
        Kept("50 trips", () => Rule(trips: 50)),
        Kept("100 trips", () => Rule(trips: 100)),
        Kept("counts 2 s", () => Rule(counts: 2)),
        Kept("counts all", () => Rule(counts: 1_000)),
        Kept("20 packets", () => Rule(least: 20)),
        Kept("gain 3", () => Rule(gain: 3)),
        Kept("gain 6", () => Rule(gain: 6)),
        Kept("recent of 3", () => Rule(recent: 3)),
    ];

    static JitterAware Rule(
        int lost = 5,
        int fade = 100,
        double gain = 4,
        int recent = 2,
        int hold = 3,
        int trips = 75,
        int counts = 1,
        int least = 16,
        bool found = true,
        bool settled = true
    ) =>
        new(
            lost,
            fade * Clock.Millisecond,
            gain,
            recent,
            hold * Clock.Second,
            trips,
            counts * Clock.Second,
            least,
            found,
            settled
        );

    // Before a loss was forgotten after a second.
    static JitterAware First(
        int lost = 5,
        int fade = 100,
        int trips = 50,
        bool found = true,
        bool settled = true
    ) => Rule(lost, fade, trips: trips, counts: 1_000, least: 20, found: found, settled: settled);

    static Candidate Kept(string name, Func<KeptWindow> rule) =>
        new(name, () => new Cubic(RateCap, rule()));
}
