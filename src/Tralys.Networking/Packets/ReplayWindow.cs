namespace Tralys.Networking.Packets;

[FramePath]
internal sealed class ReplayWindow
{
    const int Size = 8192;
    const int BitsPerWord = 64;

    readonly ulong[] seen = new ulong[Size / BitsPerWord];

    public long Largest { get; private set; } = -1;

    public bool IsNew(long number) =>
        number > Largest || (number > Largest - Size && (Word(number) & Bit(number)) == 0);

    public void Mark(long number)
    {
        if (number > Largest)
        {
            if (number - Largest >= Size)
                Array.Clear(seen);
            else
                Forget(Largest + 1, number);
            Largest = number;
        }
        Word(number) |= Bit(number);
    }

    // By whole words, or a peer that jumps ahead in every packet would cost us thousands of steps for each.
    void Forget(long from, long upTo)
    {
        while (from < upTo)
        {
            var next = Math.Min(upTo, (from | (BitsPerWord - 1)) + 1);
            var isWhole = next - from == BitsPerWord;
            Word(from) &= isWhole
                ? 0
                : ~(((1UL << (int)(next - from)) - 1) << (int)(from % BitsPerWord));
            from = next;
        }
    }

    ref ulong Word(long number) => ref seen[(int)(number % Size) / BitsPerWord];

    static ulong Bit(long number) => 1UL << (int)(number % BitsPerWord);
}
