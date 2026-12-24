using Tralys.Networking.Spikes.Engine;

namespace Tralys.Networking.Spikes.Workers;

sealed class Wheel
{
    const int Slots = 2048;
    const int None = -1;
    readonly int[] heads = new int[Slots];
    readonly int[] next;
    readonly int[] previous;
    readonly int[] slotOf;
    readonly long[] due;
    long at;

    public Wheel(int members, long now)
    {
        next = new int[members];
        previous = new int[members];
        slotOf = new int[members];
        due = new long[members];
        at = now / Clock.Millisecond;
        Array.Fill(heads, None);
        Array.Fill(slotOf, None);
    }

    public void Schedule(int member, long when)
    {
        due[member] = when;
        var slot = (int)(
            Math.Clamp((when / Clock.Millisecond) + 1, at + 1, at + Slots - 1) % Slots
        );
        if (slotOf[member] == slot)
            return;
        Unlink(member);
        slotOf[member] = slot;
        previous[member] = None;
        next[member] = heads[slot];
        if (heads[slot] != None)
            previous[heads[slot]] = member;
        heads[slot] = member;
    }

    public int Take(long now)
    {
        for (var today = now / Clock.Millisecond; at < today; at++)
        {
            while (heads[(at + 1) % Slots] is not None and var member)
            {
                Unlink(member);
                if (due[member] <= now)
                    return member;
                at++;
                Schedule(member, due[member]);
                at--;
            }
        }
        return None;
    }

    void Unlink(int member)
    {
        var slot = slotOf[member];
        if (slot == None)
            return;
        if (previous[member] == None)
            heads[slot] = next[member];
        else
            next[previous[member]] = next[member];
        if (next[member] != None)
            previous[next[member]] = previous[member];
        slotOf[member] = None;
    }
}
