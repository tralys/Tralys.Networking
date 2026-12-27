using Tralys.Networking.Engine;

namespace Tralys.Networking.Endpoints;

[FramePath]
internal sealed class ResetLimit(long now)
{
    const int PerSecond = 10_000;
    const int AtOnce = 1_000;
    const int Slots = 1 << 14;
    const long Again = 250 * Micros.Millisecond;

    readonly long[] nextAt = new long[Slots];
    PacketBudget budget = new(now, PerSecond, AtOnce);

    // By slot, not by id: two ids that share one would push each other out, and get as many as they ask for.
    public bool TrySpend(ulong id, long now)
    {
        ref var next = ref nextAt[(id >> 16) % Slots];
        if (now < next || !budget.TrySpend(now))
            return false;
        next = now + Again;
        return true;
    }
}
