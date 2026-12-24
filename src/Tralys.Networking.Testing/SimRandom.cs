namespace Tralys.Networking.Testing;

// SplitMix64. A seed is mixed first, or neighbouring seeds would draw one sequence, shifted.
sealed class SimRandom(ulong seed)
{
    const ulong Step = 0x9E37_79B9_7F4A_7C15;

    ulong state = Mix(Mix(seed) ^ 0xD1B5_4A32_D192_ED03);

    public ulong Next() => Mix(state += Step);

    public long Below(long exclusive) => (long)(Next() % (ulong)exclusive);

    public int Below(int exclusive) => (int)Below((long)exclusive);

    public int Between(int low, int high) => low + Below(high - low + 1);

    public bool Chance(int percent) => Below(100) < percent;

    public SimRandom Fork() => new(Next());

    public void Fill(Span<byte> target)
    {
        foreach (ref var value in target)
            value = (byte)Next();
    }

    static ulong Mix(ulong z)
    {
        z += Step;
        z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9;
        z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EB;
        return z ^ (z >> 31);
    }
}
