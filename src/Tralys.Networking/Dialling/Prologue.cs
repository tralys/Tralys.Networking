using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using Tralys.Networking.Packets;
using Tralys.Networking.Paths;

namespace Tralys.Networking.Dialling;

internal enum PrologueKind : byte
{
    Hello = 1,
    Welcome,
    Refuse,
    Choice,
    Started,
}

internal sealed record Hello(
    ushort Version,
    uint Window,
    string BuildId,
    ulong[] Fingerprints,
    byte[] Application
);

internal sealed record UdpOffer(
    ushort Port,
    PathId[] Ids,
    PacketSecret ClientSecret,
    PacketSecret ServerSecret
) : IDisposable
{
    public void Dispose()
    {
        ClientSecret.Dispose();
        ServerSecret.Dispose();
    }
}

internal sealed record Welcome(ushort Version, uint Window, long SilenceLimit, UdpOffer? Udp);

// What every TLS and WebSocket link opens with. A client of any age must be able to read a Hello's answer, so Hello and Refuse never change.
internal static class Prologue
{
    public const ushort Version = 2;
    public const int HeaderSize = 8;
    public const int LargestBody = 4_096;
    public const int MostBuildIdBytes = 64;
    public const int MostFingerprints = 8;
    const int MostTextBytes = 512;

    // What is left of a Hello beside the longest build id and every fingerprint.
    public const int LargestApplication = 3_900;
    const byte ChoiceUdp = 1;
    const byte ChoiceTls = 2;

    static ReadOnlySpan<byte> Opening => "TRLY\u0001"u8;

    public static int LimitOf(PrologueKind kind) =>
        kind switch
        {
            PrologueKind.Hello => LargestBody,
            PrologueKind.Welcome => 1_024,
            PrologueKind.Refuse => 1_024,
            PrologueKind.Choice => 1,
            PrologueKind.Started => 0,
            _ => -1,
        };

    public static bool TryReadHeader(
        ReadOnlySpan<byte> header,
        out PrologueKind kind,
        out int length
    )
    {
        kind = (PrologueKind)header[5];
        length = BinaryPrimitives.ReadUInt16BigEndian(header[6..]);
        return header.StartsWith(Opening) && length <= LimitOf(kind);
    }

    public static byte[] Write(Hello hello)
    {
        var body = new BodyWriter(new byte[LimitOf(PrologueKind.Hello)]);
        body.Put(hello.Version);
        body.Put(hello.Window);
        body.PutText(hello.BuildId, MostBuildIdBytes);
        body.Put((byte)hello.Fingerprints.Length);
        foreach (var fingerprint in hello.Fingerprints)
            body.Put(fingerprint);
        body.PutBytes(hello.Application);
        return Seal(PrologueKind.Hello, body.Written);
    }

    // The secrets are drawn into the message itself, so that no other copy of them is left to wipe.
    public static byte[] Write(
        ushort version,
        uint window,
        long silenceLimit,
        ushort udpPort,
        ReadOnlySpan<PathId> ids,
        EntropySource entropy,
        out UdpOffer? offer
    )
    {
        var body = new BodyWriter(new byte[LimitOf(PrologueKind.Welcome)]);
        body.Put(version);
        body.Put(window);
        body.Put((uint)(silenceLimit / Micros.Millisecond));
        body.Put(udpPort);
        offer = null;
        if (udpPort != 0)
        {
            foreach (var id in ids)
            {
                body.Put(id.Value);
                body.Put(id.ResetToken);
            }
            var client = body.Take(PacketSecret.Size);
            var server = body.Take(PacketSecret.Size);
            entropy(client);
            entropy(server);
            offer = new UdpOffer(
                udpPort,
                ids.ToArray(),
                new PacketSecret(client),
                new PacketSecret(server)
            );
        }
        var message = Seal(PrologueKind.Welcome, body.Written);
        CryptographicOperations.ZeroMemory(body.Written);
        return message;
    }

    public static byte[] Write(Refusal refusal)
    {
        var body = new BodyWriter(new byte[LimitOf(PrologueKind.Refuse)]);
        body.Put(refusal.Reason);
        body.PutText(refusal.Text, MostTextBytes);
        return Seal(PrologueKind.Refuse, body.Written);
    }

    public static byte[] WriteChoice(bool isUdp) =>
        Seal(PrologueKind.Choice, [isUdp ? ChoiceUdp : ChoiceTls]);

    public static byte[] WriteStarted() => Seal(PrologueKind.Started, []);

    public static Hello? ReadHello(ReadOnlySpan<byte> bytes)
    {
        var body = new BodyReader(bytes);
        if (
            !body.TryRead(out ushort version)
            || !body.TryRead(out uint window)
            || !body.TryReadBytes(MostBuildIdBytes, out var buildId)
            || !body.TryRead(out byte count)
            || count > MostFingerprints
        )
            return null;
        var fingerprints = new ulong[count];
        foreach (ref var fingerprint in fingerprints.AsSpan())
            if (!body.TryRead(out fingerprint))
                return null;
        return body.TryReadBytes(LargestBody, out var application)
            ? new Hello(
                version,
                window,
                Encoding.UTF8.GetString(buildId),
                fingerprints,
                application.ToArray()
            )
            : null;
    }

    public static Welcome? ReadWelcome(Span<byte> bytes)
    {
        var body = new BodyReader(bytes);
        if (
            !body.TryRead(out ushort version)
            || !body.TryRead(out uint window)
            || !body.TryRead(out uint milliseconds)
            || !body.TryRead(out ushort port)
        )
            return null;
        var silenceLimit = milliseconds * Micros.Millisecond;
        if (!NetTiming.IsSilenceLimit(silenceLimit))
            return null;
        if (port == 0)
            return new Welcome(version, window, silenceLimit, null);
        var ids = new PathId[HeldIds.Limit];
        for (var i = 0; i < ids.Length; i++)
        {
            if (!body.TryRead(out ulong id) || !body.TryRead(out UInt128 token))
                return null;
            ids[i] = new PathId(i, id, token);
        }
        if (
            !body.TryTake(PacketSecret.Size, out var client)
            || !body.TryTake(PacketSecret.Size, out var server)
        )
            return null;
        var offer = new UdpOffer(port, ids, new PacketSecret(client), new PacketSecret(server));
        CryptographicOperations.ZeroMemory(bytes);
        return new Welcome(version, window, silenceLimit, offer);
    }

    public static Refusal? ReadRefusal(ReadOnlySpan<byte> bytes)
    {
        var body = new BodyReader(bytes);
        return body.TryRead(out uint reason) && body.TryReadBytes(MostTextBytes, out var text)
            ? new Refusal(reason, Encoding.UTF8.GetString(text))
            : null;
    }

    public static bool TryReadChoice(ReadOnlySpan<byte> bytes, out bool isUdp)
    {
        isUdp = bytes is [ChoiceUdp];
        return bytes is [ChoiceUdp or ChoiceTls];
    }

    static byte[] Seal(PrologueKind kind, ReadOnlySpan<byte> body)
    {
        var message = new byte[HeaderSize + body.Length];
        Opening.CopyTo(message);
        message[5] = (byte)kind;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(6), (ushort)body.Length);
        body.CopyTo(message.AsSpan(HeaderSize));
        return message;
    }

    ref struct BodyWriter(Span<byte> target)
    {
        readonly Span<byte> target = target;
        int at;

        public readonly Span<byte> Written => target[..at];

        public Span<byte> Take(int length)
        {
            var part = target.Slice(at, length);
            at += length;
            return part;
        }

        public void Put(byte value) => Take(1)[0] = value;

        public void Put(ushort value) =>
            BinaryPrimitives.WriteUInt16BigEndian(Take(sizeof(ushort)), value);

        public void Put(uint value) =>
            BinaryPrimitives.WriteUInt32BigEndian(Take(sizeof(uint)), value);

        public void Put(ulong value) =>
            BinaryPrimitives.WriteUInt64BigEndian(Take(sizeof(ulong)), value);

        public void Put(UInt128 value) =>
            BinaryPrimitives.WriteUInt128BigEndian(Take(StatelessReset.TokenSize), value);

        public void PutBytes(scoped ReadOnlySpan<byte> bytes)
        {
            Put((ushort)bytes.Length);
            bytes.CopyTo(Take(bytes.Length));
        }

        // Text past its limit is cut between two characters.
        public void PutText(string text, int most)
        {
            Span<byte> encoded = stackalloc byte[most];
            Utf8.FromUtf16(text, encoded, out _, out var length);
            PutBytes(encoded[..length]);
        }
    }

    ref struct BodyReader(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> rest = bytes;

        public bool TryTake(int length, out ReadOnlySpan<byte> part)
        {
            part = default;
            if (length > rest.Length)
                return false;
            part = rest[..length];
            rest = rest[length..];
            return true;
        }

        public bool TryRead(out byte value)
        {
            value = TryTake(1, out var part) ? part[0] : default;
            return part.Length > 0;
        }

        public bool TryRead(out ushort value)
        {
            value = TryTake(sizeof(ushort), out var part)
                ? BinaryPrimitives.ReadUInt16BigEndian(part)
                : default;
            return part.Length > 0;
        }

        public bool TryRead(out uint value)
        {
            value = TryTake(sizeof(uint), out var part)
                ? BinaryPrimitives.ReadUInt32BigEndian(part)
                : default;
            return part.Length > 0;
        }

        public bool TryRead(out ulong value)
        {
            value = TryTake(sizeof(ulong), out var part)
                ? BinaryPrimitives.ReadUInt64BigEndian(part)
                : default;
            return part.Length > 0;
        }

        public bool TryRead(out UInt128 value)
        {
            value = TryTake(StatelessReset.TokenSize, out var part)
                ? BinaryPrimitives.ReadUInt128BigEndian(part)
                : default;
            return part.Length > 0;
        }

        public bool TryReadBytes(int most, out ReadOnlySpan<byte> bytes)
        {
            bytes = default;
            return TryRead(out ushort length) && length <= most && TryTake(length, out bytes);
        }
    }
}
