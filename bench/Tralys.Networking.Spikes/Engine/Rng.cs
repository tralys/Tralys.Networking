namespace Tralys.Networking.Spikes.Engine;

sealed class Rng(ulong seed)
{
    const ulong Step = 0x9E3779B97F4A7C15UL;

    // Seeding with a multiple of Step would make neighbouring seeds one sequence, shifted by a draw.
    ulong state = Mix(Mix(seed) ^ 0xD1B54A32D192ED03UL);

    public ulong Next() => Mix(state += Step);

    public double NextDouble() => (Next() >> 11) * (1.0 / (1UL << 53));

    public long Below(long exclusive) => exclusive <= 0 ? 0 : (long)(Next() % (ulong)exclusive);

    public bool Chance(double p) => p > 0 && NextDouble() < p;

    static ulong Mix(ulong z)
    {
        z += Step;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
