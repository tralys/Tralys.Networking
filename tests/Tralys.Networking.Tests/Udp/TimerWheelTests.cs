using Tralys.Networking.Testing;
using Tralys.Networking.Udp;

namespace Tralys.Networking.Tests.Udp;

public class TimerWheelTests
{
    [Test]
    [Category(Seeds.Category)]
    [DisplayName(
        "A timer goes off once, never early and at most a millisecond late, near or far, moved or not"
    )]
    public async Task MatchesAList()
    {
        var wrong = new List<string>();
        foreach (var seed in Seeds.Scaled(200, usuallyFrom: 1))
        {
            var rng = new SimRandom(seed);
            var now = (long)rng.Below(10_000_000);
            var wheel = new TimerWheel<object>(now);
            var timers = Enumerable
                .Range(0, 20)
                .Select(i => new TimerWheel<object>.Timer(i))
                .ToList();
            var due = timers.ToDictionary(timer => timer.Owner, _ => Micros.Never);
            for (var step = 0; step < 400; step++)
            {
                var timer = timers[rng.Below(timers.Count)];
                due[timer.Owner] = rng.Below(4) switch
                {
                    0 => Micros.Never,
                    1 => now + rng.Below(5_000),
                    2 => now + rng.Below(3_000_000),
                    _ => now + rng.Below(20_000_000),
                };
                wheel.Set(timer, due[timer.Owner]);
                now += rng.Chance(5) ? rng.Below(6_000_000) : rng.Below(20_000);
                while (wheel.TakeDue(now) is { } owner)
                {
                    if (due[owner] > now)
                        wrong.Add($"seed {seed}: {due[owner] - now} us early or twice");
                    due[owner] = Micros.Never;
                }
                if (wheel.NextAt() > due.Values.Min() + Micros.Millisecond)
                    wrong.Add($"seed {seed}: the next is said to be due too late");
                foreach (var (owner, at) in due)
                    if (at < now - Micros.Millisecond)
                        wrong.Add($"seed {seed}: timer {owner} is {now - at} us late");
            }
        }

        await Assert.That(wrong).IsEmpty();
    }
}
