namespace Tralys.Networking.Tests;

public class VarintTests
{
    [Test]
    [DisplayName("RFC 9000 A.1: $value is $hex")]
    [Arguments("c2197c5eff14e88c", 151_288_809_941_952_652)]
    [Arguments("9d7f3e7d", 494_878_333)]
    [Arguments("7bbd", 15_293)]
    [Arguments("25", 37)]
    public async Task Examples(string hex, long value)
    {
        var bytes = Convert.FromHexString(hex);
        var written = new byte[Varint.MaxSize];
        var size = Varint.Write(written, value);
        var isWhole = Varint.TryRead(bytes, out var read, out _);
        var isCut = !Varint.TryRead(bytes.AsSpan(..^1), out _, out _);

        await Assert.That(Convert.ToHexStringLower(written.AsSpan(0, size))).IsEqualTo(hex);
        await Assert.That(isWhole && isCut).IsTrue();
        await Assert.That(read).IsEqualTo(value);
    }

    [Test]
    [DisplayName("RFC 9000 §16: a size changes at 2^6, 2^14 and 2^30")]
    [Arguments(63, 1)]
    [Arguments(64, 2)]
    [Arguments(16_383, 2)]
    [Arguments(16_384, 4)]
    [Arguments(1_073_741_823, 4)]
    [Arguments(1_073_741_824, 8)]
    public async Task Boundaries(long value, int expected)
    {
        var written = new byte[Varint.MaxSize];
        var size = Varint.Write(written, value);
        Varint.TryRead(written, out var read, out _);

        await Assert.That(size).IsEqualTo(expected);
        await Assert.That(read).IsEqualTo(value);
    }
}
