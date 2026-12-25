using Tralys.Networking.Testing;

namespace Tralys.Networking.Tests;

static class Garbled
{
    public static byte[] Make(ReadOnlySpan<byte> whole, SimRandom rng)
    {
        var bytes = new List<byte>(whole.ToArray());
        for (var edits = rng.Between(1, 3); edits > 0 && bytes.Count > 0; edits--)
        {
            var at = rng.Below(bytes.Count);
            var length = Math.Min(rng.Between(1, 12), bytes.Count - at);
            switch (rng.Below(4))
            {
                case 0:
                    bytes.RemoveRange(at, length);
                    break;
                case 1:
                    bytes.InsertRange(at, bytes.GetRange(at, length));
                    break;
                case 2:
                    bytes[at] = (byte)(rng.Below(3) - 1);
                    break;
                default:
                    bytes[at] = (byte)rng.Next();
                    break;
            }
        }
        return [.. bytes];
    }
}
