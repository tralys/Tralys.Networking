using Tralys.Networking.Packets;
using Tralys.Networking.Paths;

namespace Tralys.Networking.Tests.Engine;

sealed record SeenFrame(byte Type, long[] Values, byte[] Data);

sealed record SeenPacket(long Number, int Size, List<SeenFrame> Frames)
{
    public Route To { get; init; }
    public bool IsProbe { get; init; }

    public bool Has(byte type) => Frames.Exists(frame => frame.Type == type);

    public SeenFrame? Stream => Frames.Find(frame => frame.Type is >= 0x08 and <= 0x0f);
    public SeenFrame? Ack => Frames.Find(frame => frame.Type == FrameType.Ack);
    public bool IsEliciting =>
        Frames.Exists(frame => frame.Type is not (0x00 or 0x02 or 0x1c or 0x1d));
}

// The other end of an engine, saying exactly what the test tells it to.
sealed class ScriptedPeer(End end)
{
    readonly PacketSealer sealer = new PacketSecret(End.SecretOf(!end.IsServer)).Seal();
    readonly PacketOpener opener = new PacketSecret(End.SecretOf(end.IsServer)).Open(false);
    long next;

    public ulong UseId { get; set; } = End.FirstIds[0];
    public Route From { get; set; } = new(default, 0);

    public static (End End, ScriptedPeer Peer) With(EndSetup setup)
    {
        var end = new End(setup);
        return (end, new ScriptedPeer(end));
    }

    public static byte[] Hex(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    public long Send(string frames, long now, long? number = null, byte flags = 0) =>
        Send(Hex(frames), now, number, flags);

    public long Send(byte[] frames, long now, long? number = null, byte flags = 0)
    {
        next = number ?? next;
        end.Core.OnPacket(Seal(frames, flags), From, now);
        return next - 1;
    }

    public byte[] Seal(byte[] frames, byte flags = 0)
    {
        var id = end.IsServer ? Convert.FromHexString($"{UseId:x16}") : [];
        var numberAt = 1 + id.Length;
        var padding = frames.Length == 0 ? 0 : Math.Max(0, 4 - frames.Length);
        var packet = new byte[numberAt + 4 + frames.Length + padding + PacketKey.TagSize];
        packet[0] = (byte)((HeaderFlags.Short | 3) ^ flags);
        id.CopyTo(packet, 1);
        PacketNumber.Write(packet.AsSpan(numberAt, 4), next);
        frames.CopyTo(packet, numberAt + 4);
        sealer.Seal(packet, numberAt, 4, next++);
        return packet;
    }

    public void Ack(long now, params (long Low, long High)[] newestFirst)
    {
        var frames = new byte[256];
        var writer = new FrameWriter(frames);
        writer.Put(FrameType.Ack);
        writer.Put(newestFirst[0].High);
        writer.Put((byte)0);
        writer.Put((long)newestFirst.Length - 1);
        writer.Put(newestFirst[0].High - newestFirst[0].Low);
        for (var i = 1; i < newestFirst.Length; i++)
        {
            writer.Put(newestFirst[i - 1].Low - newestFirst[i].High - 2);
            writer.Put(newestFirst[i].High - newestFirst[i].Low);
        }
        Send(frames[..writer.At], now);
    }

    public void Prove(long now)
    {
        var asked = Read(now)
            .SelectMany(packet => packet.Frames)
            .First(frame => frame.Type == FrameType.PathChallenge);
        Send($"1b {asked.Values[0]:x16} 1a 0102030405060708", now);
        var answer = Read(now).First(packet => packet.Has(FrameType.PathResponse)).Number;
        Ack(now, (answer, answer));
    }

    public void Deliver(byte[] packet, long now) => end.Core.OnPacket(packet, From, now);

    public List<SeenPacket> Read(long now)
    {
        var seen = new List<SeenPacket>();
        while (true)
        {
            var isProbe = end.Core.Recovery.ProbesDue > 0;
            if (end.Write(now, out var route) is not { } packet)
                return seen;
            seen.Add(Open(packet) with { To = route, IsProbe = isProbe });
        }
    }

    public List<(long At, SeenPacket Packet)> Run(long until) => [.. Sent(until)];

    public (long At, SeenPacket Packet) RunUntil(Func<SeenPacket, bool> isFound) =>
        Sent(20 * Micros.Second).First(one => isFound(one.Packet));

    IEnumerable<(long At, SeenPacket Packet)> Sent(long until)
    {
        var (last, turns) = (0L, 0);
        for (var now = 0L; (now = end.Core.Deadline(now)) < until; last = now)
        {
            turns = now > last ? 0 : turns + 1;
            if (turns > 1_000)
                throw new InvalidOperationException($"it spins at {now}");
            end.Core.OnDeadline(now);
            foreach (var packet in Read(now))
                yield return (now, packet);
        }
    }

    public SeenPacket Open(byte[] packet)
    {
        if (
            Opening.Genuine
            != opener.Open(
                packet,
                end.IsServer ? 1 : 1 + ShortPacket.IdSize,
                out var number,
                out var bodyAt
            )
        )
            throw new InvalidOperationException("the engine wrote a packet that does not open");
        var frames = new List<SeenFrame>();
        var reader = new FrameReader(packet.AsSpan(bodyAt..^PacketKey.TagSize));
        while (reader.TryRead(out var type))
        {
            long[] values = [];
            byte[] data = [];
            switch (type)
            {
                case FrameType.Padding or FrameType.Ping or FrameType.HandshakeDone:
                    break;
                case FrameType.Ack:
                    AckRanges.TryRead(ref reader, out var ranges, out var delay);
                    var read = new List<long> { delay };
                    while (ranges.TryNext(out var range))
                        read.AddRange([range.Start, range.End - 1]);
                    values = [.. read];
                    break;
                case >= 0x08 and <= 0x0f:
                    reader.TryRead(out _);
                    reader.TryRead(out var offset);
                    reader.TryRead(out var length);
                    reader.TryRead(length, out var bytes);
                    values = [offset];
                    data = bytes.ToArray();
                    break;
                case FrameType.MaxStreamData or FrameType.StreamDataBlocked:
                    reader.TryRead(out _);
                    reader.TryRead(out var limit);
                    values = [limit];
                    break;
                case FrameType.CloseTransport or FrameType.CloseApplication:
                    reader.TryRead(out var code);
                    values = [code];
                    reader.TryRead(reader.Left, out _);
                    break;
                case FrameType.PathChallenge or FrameType.PathResponse:
                    reader.TryReadFixed(out var token);
                    values = [token];
                    break;
                case FrameType.RetireConnectionId:
                    reader.TryRead(out var retired);
                    values = [retired];
                    break;
                case FrameType.NewConnectionId:
                    reader.TryRead(out var sequence);
                    reader.TryRead(2, out _);
                    reader.TryReadFixed(out var id);
                    reader.TryReadFixed(out var tokenStart);
                    reader.TryReadFixed(out var tokenEnd);
                    values = [sequence, id, tokenStart, tokenEnd];
                    break;
                default:
                    throw new InvalidOperationException($"the engine sent frame type {type:x2}");
            }
            frames.Add(new SeenFrame((byte)type, values, data));
        }
        return new SeenPacket(number, packet.Length, frames);
    }
}
