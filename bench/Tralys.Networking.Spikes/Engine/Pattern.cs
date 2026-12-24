namespace Tralys.Networking.Spikes.Engine;

static class Pattern
{
    const int Period = 1 << 16;
    static readonly byte[] bytes = Fill();

    public static ReadOnlySpan<byte> At(long offset, int length) =>
        bytes.AsSpan((int)(offset & (Period - 1)), length);

    static byte[] Fill()
    {
        var rng = new Rng(1);
        var filled = new byte[Period * 2];
        for (var i = 0; i < Period; i++)
            filled[i] = filled[i + Period] = (byte)rng.Next();
        return filled;
    }
}
