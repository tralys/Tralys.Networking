using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Tralys.Networking.Spikes.Engine;

sealed class Sealer : IDisposable
{
    readonly AesGcm packetKey;
    readonly Aes headerKey;
    readonly byte[] vector = new byte[12];

    public Sealer(ulong seed)
    {
        Span<byte> secret = stackalloc byte[44];
        HKDF.Expand(
            HashAlgorithmName.SHA256,
            SHA256.HashData(BitConverter.GetBytes(seed)),
            secret,
            []
        );
        packetKey = new AesGcm(secret[..16], SpikeEngine.Tag);
        headerKey = Aes.Create();
        headerKey.Key = secret[16..32].ToArray();
        secret[32..].CopyTo(vector);
    }

    public void Seal(Span<byte> packet)
    {
        Span<byte> nonce = stackalloc byte[12];
        Nonce(packet, nonce);
        var body = packet[SpikeEngine.Header..^SpikeEngine.Tag];
        packetKey.Encrypt(
            nonce,
            body,
            body,
            packet[^SpikeEngine.Tag..],
            packet[..SpikeEngine.Header]
        );
        Mask(packet);
    }

    public bool Open(Span<byte> packet)
    {
        if (packet.Length < SpikeEngine.Header + SpikeEngine.Tag)
            return false;
        Mask(packet);
        Span<byte> nonce = stackalloc byte[12];
        Nonce(packet, nonce);
        var body = packet[SpikeEngine.Header..^SpikeEngine.Tag];
        try
        {
            packetKey.Decrypt(
                nonce,
                body,
                packet[^SpikeEngine.Tag..],
                body,
                packet[..SpikeEngine.Header]
            );
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
    }

    void Nonce(ReadOnlySpan<byte> packet, Span<byte> nonce)
    {
        vector.CopyTo(nonce);
        var number = BinaryPrimitives.ReadUInt32BigEndian(packet[9..]);
        BinaryPrimitives.WriteUInt32BigEndian(
            nonce[8..],
            BinaryPrimitives.ReadUInt32BigEndian(nonce[8..]) ^ number
        );
    }

    void Mask(Span<byte> packet)
    {
        Span<byte> mask = stackalloc byte[16];
        headerKey.EncryptEcb(packet.Slice(SpikeEngine.Header, 16), mask, PaddingMode.None);
        packet[0] ^= (byte)(mask[0] & 0x1F);
        for (var i = 0; i < 4; i++)
            packet[9 + i] ^= mask[i + 1];
    }

    public void Dispose()
    {
        packetKey.Dispose();
        headerKey.Dispose();
    }
}
