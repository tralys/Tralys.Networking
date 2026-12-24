using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Tralys.Networking.Judge.Tests;

// Derived apart from the library, so that a mistake there does not agree with itself.
readonly record struct JudgeKeys(byte[] Key, byte[] Vector, byte[] HeaderKey)
{
    public static JudgeKeys From(ReadOnlySpan<byte> secret) =>
        new(
            Expand(secret, "quic key", 16),
            Expand(secret, "quic iv", 12),
            Expand(secret, "quic hp", 16)
        );

    static byte[] Expand(ReadOnlySpan<byte> secret, string label, int length)
    {
        Span<byte> info = stackalloc byte[4 + 6 + label.Length];
        BinaryPrimitives.WriteUInt16BigEndian(info, (ushort)length);
        info[2] = (byte)(6 + label.Length);
        Encoding.ASCII.GetBytes("tls13 ", info[3..]);
        Encoding.ASCII.GetBytes(label, info[9..]);
        info[^1] = 0;
        var output = new byte[length];
        HKDF.Expand(HashAlgorithmName.SHA256, secret, output, info);
        return output;
    }
}
