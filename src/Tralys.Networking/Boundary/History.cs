using Tralys.Networking.Endpoints;

namespace Tralys.Networking.Boundary;

// The worker's alone until it marks the connection Down, and the loop's alone from then on, so none of it is a cell but what is written last, which shows the checker the handover.
[FramePath]
internal sealed class History(RunningClock? clock) : IShared
{
    const int Size = 32;

    readonly Entry[] entries = new Entry[Size];
    int noted;
    bool isOver;

    public Cell EndedAt;

    public struct Entry
    {
        public long At;
        public long LastAt;
        public int Number;
        public ushort Times;
        public Decision What;
    }

    public int Id { get; set; }

    // How many the login took, which stay when later ones make room.
    public int Login { get; private set; }
    public int LeftOut => Math.Max(0, noted - Size);
    public int Count => Math.Min(noted, Size);

    public Entry this[int index] => At(index < Login ? index : index + LeftOut);

    // Counted with the same one since the last silence began or ended, or a lossy link would soon leave nothing else.
    public void Note(Decision what, int number = 0)
    {
        if (isOver)
            return;
        var now = clock?.Now ?? 0;
        for (var i = noted - 1; i >= Login + LeftOut; i--)
        {
            ref var entry = ref At(i);
            if (entry.What == what)
            {
                entry.LastAt = now;
                entry.Times = (ushort)Math.Min(entry.Times + 1, ushort.MaxValue);
                entry.Number =
                    what == Decision.StoodStill ? Math.Max(entry.Number, number) : number;
                return;
            }
            if (entry.What is Decision.Silent or Decision.Heard)
                break;
        }
        At(noted++) = new Entry
        {
            At = now,
            LastAt = now,
            Number = number,
            Times = 1,
            What = what,
        };
        if (what is Decision.UpOnUdp or Decision.UpOnLink)
            Login = noted;
    }

    public void End<TMemory>()
        where TMemory : struct, IMemory
    {
        isOver = true;
        TMemory.PlainSet(ref EndedAt, clock?.Now ?? 0);
    }

    ref Entry At(int index) =>
        ref entries[index < Login ? index : Login + ((index - Login) % (Size - Login))];
}
