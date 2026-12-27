using System.Security.Cryptography;

namespace Tralys.Networking.Packets;

internal enum Opening
{
    Genuine,
    Copy,
    Forged,
    Malformed,
}

[FramePath]
internal sealed class PacketOpener(PacketKey key, bool canEncryptTwice, long failures) : IDisposable
{
    readonly ReplayWindow window = new();
    readonly byte[] again = canEncryptTwice ? new byte[ShortPacket.LargestReceived] : [];
    bool isWary;

    public long Failures { get; private set; } = failures;

    public long Largest => window.Largest;

    // Opens in place. Only a packet that verified moves the window, so a forgery cannot use up a number.
    public Opening Open(Span<byte> packet, int numberAt, out long number, out int bodyAt)
    {
        number = -1;
        bodyAt = 0;
        if (packet.Length < numberAt + PacketNumber.MaxSize + PacketKey.SampleSize)
            return Opening.Malformed;
        Span<byte> mask = stackalloc byte[PacketKey.SampleSize];
        key.Mask(packet.Slice(numberAt + PacketNumber.MaxSize, PacketKey.SampleSize), mask);
        packet[0] ^= (byte)(mask[0] & HeaderFlags.Protected);
        var numberSize = (packet[0] & HeaderFlags.NumberSize) + 1;
        for (var i = 0; i < numberSize; i++)
            packet[numberAt + i] ^= mask[i + 1];
        bodyAt = numberAt + numberSize;
        number = PacketNumber.Read(packet[numberAt..bodyAt], window.Largest);
        var isGenuine = isWary
            ? VerifyByEncrypting(number, packet, bodyAt)
            : VerifyByDecrypting(number, packet, bodyAt);
        if (!isGenuine || (packet[0] & HeaderFlags.KeyPhase) != 0)
        {
            Failures++;
            return Opening.Forged;
        }
        if (!window.IsNew(number))
            return Opening.Copy;
        window.Mark(number);
        return Opening.Genuine;
    }

    bool VerifyByDecrypting(long number, Span<byte> packet, int bodyAt)
    {
        try
        {
            key.Decrypt(
                number,
                packet[..bodyAt],
                packet[bodyAt..^PacketKey.TagSize],
                packet[^PacketKey.TagSize..]
            );
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            isWary = canEncryptTwice;
            return false;
        }
    }

    // Costs a flood of forgeries no exceptions. The tag computed here would make a forgery valid, so it never leaves.
    bool VerifyByEncrypting(long number, Span<byte> packet, int bodyAt)
    {
        var body = packet[bodyAt..^PacketKey.TagSize];
        Span<byte> tag = stackalloc byte[PacketKey.TagSize];
        key.Encrypt(number, packet[..bodyAt], body, body, tag);
        key.Encrypt(number, packet[..bodyAt], body, again.AsSpan(0, body.Length), tag);
        var isGenuine = CryptographicOperations.FixedTimeEquals(tag, packet[^PacketKey.TagSize..]);
        CryptographicOperations.ZeroMemory(tag);
        if (!isGenuine)
            CryptographicOperations.ZeroMemory(body);
        return isGenuine;
    }

    public void Dispose() => key.Dispose();
}
