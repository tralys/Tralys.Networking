using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Tralys.Networking.Packets;

internal sealed class PacketSecret : IDisposable
{
    public const int Size = 32;

    readonly byte[] bytes = GC.AllocateArray<byte>(Size, pinned: true);
    bool isUsed;

    public PacketSecret(ReadOnlySpan<byte> secret)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(secret.Length, Size);
        secret.CopyTo(bytes);
    }

    public PacketSealer Seal(long firstNumber = 0) => new(Take(), firstNumber);

    public PacketOpener Open(bool canEncryptTwice, long failures = 0) =>
        new(Take(), canEncryptTwice, failures);

    public void Dispose()
    {
        isUsed = true;
        CryptographicOperations.ZeroMemory(bytes);
    }

    // Once: a second sender would count from 0 again under the same key, and one repeated nonce gives the key away.
    PacketKey Take()
    {
        if (isUsed)
            throw new InvalidOperationException("a packet secret serves one sender or receiver");
        isUsed = true;
        try
        {
            return new PacketKey(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}

[FramePath]
internal sealed class PacketKey : IDisposable
{
    public const int TagSize = 16;
    public const int SampleSize = 16;
    const int NonceSize = 12;

    readonly AesGcm packetKey;
    readonly Aes headerKey = Aes.Create();
    readonly byte[] vector = new byte[NonceSize];

    public PacketKey(ReadOnlySpan<byte> secret)
    {
        Span<byte> key = stackalloc byte[16];
        Expand(secret, "tls13 quic key"u8, key);
        packetKey = new AesGcm(key, TagSize);
        Expand(secret, "tls13 quic hp"u8, key);
        headerKey.SetKey(key);
        CryptographicOperations.ZeroMemory(key);
        Expand(secret, "tls13 quic iv"u8, vector);
    }

    public void Encrypt(
        long number,
        ReadOnlySpan<byte> header,
        ReadOnlySpan<byte> source,
        Span<byte> target,
        Span<byte> tag
    )
    {
        Span<byte> nonce = stackalloc byte[NonceSize];
        FillNonce(number, nonce);
        packetKey.Encrypt(nonce, source, target, tag, header);
    }

    public void Decrypt(
        long number,
        ReadOnlySpan<byte> header,
        Span<byte> body,
        ReadOnlySpan<byte> tag
    )
    {
        Span<byte> nonce = stackalloc byte[NonceSize];
        FillNonce(number, nonce);
        packetKey.Decrypt(nonce, body, tag, body, header);
    }

    public void Mask(ReadOnlySpan<byte> sample, Span<byte> mask) =>
        headerKey.EncryptEcb(sample, mask, PaddingMode.None);

    void FillNonce(long number, Span<byte> nonce)
    {
        vector.CopyTo(nonce);
        var low = nonce[^8..];
        BinaryPrimitives.WriteInt64BigEndian(
            low,
            BinaryPrimitives.ReadInt64BigEndian(low) ^ number
        );
    }

    static void Expand(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> label, Span<byte> output)
    {
        Span<byte> info = stackalloc byte[4 + label.Length];
        BinaryPrimitives.WriteUInt16BigEndian(info, (ushort)output.Length);
        info[2] = (byte)label.Length;
        label.CopyTo(info[3..]);
        info[^1] = 0;
        HKDF.Expand(HashAlgorithmName.SHA256, secret, output, info);
    }

    public void Dispose()
    {
        packetKey.Dispose();
        headerKey.Dispose();
        CryptographicOperations.ZeroMemory(vector);
    }
}
