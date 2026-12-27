using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Tralys.Networking.Packets;
using Tralys.Networking.Paths;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Engine;

namespace Tralys.Networking.Judge.Tests;

// A real ngtcp2 connection with our keys.
sealed unsafe class JudgeEnd : IPeer
{
    // As many as ngtcp2 can keep beside the one in use.
    const int GivenIds = 6;

    readonly AesGcm sealing;
    readonly AesGcm opening;
    readonly Aes sendMask;
    readonly Aes receiveMask;
    readonly SimRandom random;
    readonly GCHandle self;
    readonly FramedStream stream;
    readonly nint judge;
    readonly Dictionary<ulong, int> askedOn = [];
    ulong? asked;
    ulong? answered;

    public JudgeEnd(
        bool isServer,
        byte[][] outgoing,
        byte[][] incoming,
        int window,
        ulong seed,
        bool holdsOneId
    )
    {
        var send = JudgeKeys.From(End.SecretOf(isServer));
        var receive = JudgeKeys.From(End.SecretOf(!isServer));
        sealing = new AesGcm(send.Key, 16);
        opening = new AesGcm(receive.Key, 16);
        sendMask = Aes.Create();
        sendMask.Key = send.HeaderKey;
        receiveMask = Aes.Create();
        receiveMask.Key = receive.HeaderKey;
        random = new SimRandom(seed);
        self = GCHandle.Alloc(this);
        stream = new FramedStream(outgoing, incoming);

        var calls = new NativeJudge.Calls
        {
            Seal = &Seal,
            Open = &Open,
            Mask = &Mask,
            Random = &Fill,
            Received = &OnReceived,
        };
        var setup = new NativeJudge.Setup
        {
            Server = isServer ? 1 : 0,
            Window = (ulong)window,
            PeerWindow = (ulong)window,
            Now = 0,
            PeerIds = HeldIds.Limit,
        };
        var ids = End.Numbered(End.FirstIds);
        BinaryPrimitives.WriteUInt64BigEndian(new Span<byte>(setup.ServerId, 8), ids[0].Value);
        BinaryPrimitives.WriteUInt128BigEndian(
            new Span<byte>(setup.ServerToken, 16),
            ids[0].ResetToken
        );
        send.Vector.CopyTo(new Span<byte>(setup.SendVector, 12));
        receive.Vector.CopyTo(new Span<byte>(setup.ReceiveVector, 12));
        judge = NativeJudge.New(&setup, &calls, GCHandle.ToIntPtr(self));
        if (judge == 0)
            throw new InvalidOperationException("ngtcp2 refused the setup");
        var id = stackalloc byte[8];
        var token = stackalloc byte[16];
        for (var i = 1; i <= GivenIds && !isServer && !holdsOneId; i++)
        {
            BinaryPrimitives.WriteUInt64BigEndian(new Span<byte>(id, 8), ids[i].Value);
            BinaryPrimitives.WriteUInt128BigEndian(new Span<byte>(token, 16), ids[i].ResetToken);
            Check(NativeJudge.Give(judge, (ulong)i, id, token));
        }
    }

    public bool CanMove => true;

    public int MessagesRead => stream.MessagesRead;

    public void AppendNext()
    {
        stream.OfferNext();
        NativeJudge.Offer(judge, stream.Outgoing, (ulong)stream.Offered);
    }

    public void Move(int path, long now) => Check(NativeJudge.Move(judge, path, Nanoseconds(now)));

    public long Deadline(long now) =>
        NativeJudge.Expiry(judge) is < long.MaxValue and var at
            ? (long)(at / 1_000) + 1
            : Micros.Never;

    public void OnDeadline(long now) => Check(NativeJudge.Expire(judge, Nanoseconds(now)));

    public int Write(Span<byte> packet, long now, out int path)
    {
        var to = 0;
        fixed (byte* target = packet)
        {
            var written = NativeJudge.Write(judge, target, &to, Nanoseconds(now));
            Check((int)Math.Min(0, written));
            path = to;
            if (asked is { } data)
                askedOn[data] = path;
            asked = null;
            return (int)written;
        }
    }

    public void Read(ReadOnlySpan<byte> packet, int path, long now) =>
        Check(TryRead(packet, path, now));

    public bool IsEndedBy(ReadOnlySpan<byte> packet, long now)
    {
        TryRead(packet, 0, now);
        return NativeJudge.IsDraining(judge) != 0;
    }

    public static byte[] WriteReset(int length, UInt128 token, SimRandom rng)
    {
        var packet = new byte[length];
        Span<byte> tokenBytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(tokenBytes, token);
        var random = new byte[length];
        rng.Fill(random);
        fixed (
            byte* target = packet,
                from = tokenBytes,
                unpredictable = random
        )
            Check(
                (int)
                    NativeJudge.WriteReset(
                        target,
                        (ulong)length,
                        from,
                        unpredictable,
                        (ulong)length
                    )
            );
        return packet;
    }

    // The code it would close with, or null when it has no complaint.
    public long? CloseCodeFor(ReadOnlySpan<byte> packet, long now) =>
        TryRead(packet, 0, now) is < 0 and var error ? (long)NativeJudge.CloseCode(error) : null;

    int TryRead(ReadOnlySpan<byte> packet, int path, long now)
    {
        int code;
        fixed (byte* source = packet)
            code = NativeJudge.Read(judge, source, (ulong)packet.Length, path, Nanoseconds(now));
        if (answered is { } data && askedOn.TryGetValue(data, out var way) && way != path)
            throw new InvalidOperationException("a challenge was answered on another path");
        answered = null;
        return code;
    }

    // ngtcp2 takes an answer from any path. Both sides put these frames first in a packet.
    static ulong? DataOf(byte type, byte* frames, int length) =>
        length > sizeof(ulong) && frames[0] == type
            ? BinaryPrimitives.ReadUInt64BigEndian(new ReadOnlySpan<byte>(frames + 1, 8))
            : null;

    static ulong Nanoseconds(long now) => (ulong)now * 1_000;

    static void Check(int code)
    {
        if (code < 0)
            throw new InvalidOperationException(
                $"ngtcp2: {Marshal.PtrToStringUTF8(NativeJudge.Error(code))}"
            );
    }

    static JudgeEnd Of(nint user) =>
        GCHandle.FromIntPtr(user).Target as JudgeEnd
        ?? throw new InvalidOperationException("the end is gone");

    [UnmanagedCallersOnly]
    static int Seal(
        nint user,
        byte* target,
        byte* plain,
        nuint length,
        byte* nonce,
        byte* header,
        nuint headerLength
    )
    {
        var count = (int)length;
        var end = Of(user);
        end.asked ??= DataOf(FrameType.PathChallenge, plain, count);
        end.sealing.Encrypt(
            new ReadOnlySpan<byte>(nonce, 12),
            new ReadOnlySpan<byte>(plain, count),
            new Span<byte>(target, count),
            new Span<byte>(target + count, 16),
            new ReadOnlySpan<byte>(header, (int)headerLength)
        );
        return 0;
    }

    [UnmanagedCallersOnly]
    static int Open(
        nint user,
        byte* target,
        byte* sealed_,
        nuint length,
        byte* nonce,
        byte* header,
        nuint headerLength
    )
    {
        var count = (int)length - 16;
        try
        {
            var end = Of(user);
            end.opening.Decrypt(
                new ReadOnlySpan<byte>(nonce, 12),
                new ReadOnlySpan<byte>(sealed_, count),
                new ReadOnlySpan<byte>(sealed_ + count, 16),
                new Span<byte>(target, count),
                new ReadOnlySpan<byte>(header, (int)headerLength)
            );
            end.answered = DataOf(FrameType.PathResponse, target, count);
            return 0;
        }
        catch (AuthenticationTagMismatchException)
        {
            return 1;
        }
    }

    [UnmanagedCallersOnly]
    static int Mask(nint user, int sending, byte* target, byte* sample)
    {
        var end = Of(user);
        Span<byte> mask = stackalloc byte[16];
        (sending != 0 ? end.sendMask : end.receiveMask).EncryptEcb(
            new ReadOnlySpan<byte>(sample, 16),
            mask,
            PaddingMode.None
        );
        mask[..5].CopyTo(new Span<byte>(target, 5));
        return 0;
    }

    [UnmanagedCallersOnly]
    static void Fill(nint user, byte* target, nuint length)
    {
        var random = Of(user).random;
        for (nuint i = 0; i < length; i++)
            target[i] = (byte)random.Next();
    }

    [UnmanagedCallersOnly]
    static int OnReceived(nint user, ulong offset, byte* data, nuint length) =>
        Of(user).stream.TryTake((long)offset, new ReadOnlySpan<byte>(data, (int)length)) ? 0 : 1;

    public void Dispose()
    {
        NativeJudge.Free(judge);
        stream.Dispose();
        self.Free();
        sealing.Dispose();
        opening.Dispose();
        sendMask.Dispose();
        receiveMask.Dispose();
    }
}
