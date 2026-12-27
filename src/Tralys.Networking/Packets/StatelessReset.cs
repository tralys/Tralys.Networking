using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Tralys.Networking.Packets;

[FramePath]
internal static class StatelessReset
{
    public const int TokenSize = 16;
    public const int Largest = 42;

    const int LeastRead = 1 + PacketNumber.MaxSize + PacketKey.TagSize;
    const int LeastAnswered = LeastRead + ShortPacket.IdSize;

    // Always less than it answers, or two servers could go on answering each other.
    public static int SizeFor(ReadOnlySpan<byte> packet) =>
        packet.Length < LeastAnswered
        || packet.Length > ShortPacket.Datagram
        || (packet[0] & HeaderFlags.Form) != HeaderFlags.Short
            ? 0
            : Math.Min(packet.Length - 1, Largest);

    public static void Write(Span<byte> target, UInt128 token, EntropySource entropy)
    {
        entropy(target[..^TokenSize]);
        target[0] = (byte)(HeaderFlags.Short | (target[0] & ~HeaderFlags.Form));
        BinaryPrimitives.WriteUInt128BigEndian(target[^TokenSize..], token);
    }

    public static bool Is(ReadOnlySpan<byte> packet, UInt128 token)
    {
        if (packet.Length < LeastRead)
            return false;
        Span<byte> expected = stackalloc byte[TokenSize];
        BinaryPrimitives.WriteUInt128BigEndian(expected, token);
        return CryptographicOperations.FixedTimeEquals(packet[^TokenSize..], expected);
    }
}

// Another port has another key under the same secret: its worker does not know this one's ids, and would tell a stranger what ends their sessions.
[FramePath]
internal sealed class IdKey : IDisposable
{
    const int ProofBits = 16;
    const ulong Proof = (1UL << ProofBits) - 1;

    readonly Aes cipher = Aes.Create();

    public IdKey(ReadOnlySpan<byte> secret, ushort port)
    {
        Span<byte> info = stackalloc byte[Label.Length + sizeof(ushort)];
        Label.CopyTo(info);
        BinaryPrimitives.WriteUInt16BigEndian(info[Label.Length..], port);
        Span<byte> key = stackalloc byte[16];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, key, salt: [], info);
        cipher.SetKey(key);
        CryptographicOperations.ZeroMemory(key);
    }

    static ReadOnlySpan<byte> Label => "tralys reset"u8;

    public ulong Draw(EntropySource entropy)
    {
        Span<byte> drawn = stackalloc byte[sizeof(ulong)];
        entropy(drawn);
        var random = BinaryPrimitives.ReadUInt64BigEndian(drawn) & ~Proof;
        return random | ProofOf(random);
    }

    public bool HasDrawn(ulong id) => (id & Proof) == ProofOf(id & ~Proof);

    public UInt128 TokenOf(ulong id) => Encrypt(new UInt128(id, 0));

    ulong ProofOf(ulong random) => (ulong)Encrypt(new UInt128(random, 1)) & Proof;

    UInt128 Encrypt(UInt128 value)
    {
        Span<byte> block = stackalloc byte[StatelessReset.TokenSize];
        BinaryPrimitives.WriteUInt128BigEndian(block, value);
        cipher.EncryptEcb(block, block, PaddingMode.None);
        return BinaryPrimitives.ReadUInt128BigEndian(block);
    }

    public void Dispose() => cipher.Dispose();
}
