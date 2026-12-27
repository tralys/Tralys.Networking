using Tralys.Networking.Dialling;
using Tralys.Networking.Packets;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Engine;

namespace Tralys.Networking.Tests.Dialling;

public class PrologueTests
{
    const string Hello =
        "54524c59 01 01 0021"
        + "0001 00200000 0005 312e322e33 01 1122334455667788 0009 6170702062797465 73";
    const long Limit = 12_345 * Micros.Millisecond;
    const string Refuse = "54524c59 01 03 000d" + "00000007 0007 6f6c64 20c3a9 21";

    static Reading Read(string hex, out PrologueKind kind, out byte[] body, int piece = 1)
    {
        using var reader = new PrologueReader();
        var reading = Reading.NeedsMore;
        var bytes = ScriptedPeer.Hex(hex);
        for (var at = 0; at < bytes.Length && reading == Reading.NeedsMore; at += piece)
        {
            ReadOnlySpan<byte> part = bytes.AsSpan(at, Math.Min(piece, bytes.Length - at));
            reading = reader.Read(ref part);
        }
        kind = reader.Kind;
        body = reading == Reading.Message ? reader.Body.ToArray() : [];
        return reading;
    }

    [Test]
    [DisplayName("§3.1: Hello and Refuse are these bytes for ever, and may grow at the end")]
    public async Task ForEver()
    {
        var hello = Prologue.Write(
            new Hello(1, 2_097_152, "1.2.3", [0x1122_3344_5566_7788], "app bytes"u8.ToArray())
        );
        var refuse = Prologue.Write(new Refusal(7, "old é!"));
        Read(Hello.Replace("0021", "0024") + "abcdef", out _, out var longer);
        var fromLonger = Prologue.ReadHello(longer);
        Read(Refuse.Replace("000d", "000e") + "ff", out _, out longer);

        await Assert.That(Convert.ToHexStringLower(hello)).IsEqualTo(Hello.Replace(" ", ""));
        await Assert.That(Convert.ToHexStringLower(refuse)).IsEqualTo(Refuse.Replace(" ", ""));
        await Assert.That(fromLonger?.BuildId).IsEqualTo("1.2.3");
        await Assert.That(fromLonger?.Application).IsEquivalentTo("app bytes"u8.ToArray());
        await Assert.That(Prologue.ReadRefusal(longer)).IsEqualTo(new Refusal(7, "old é!"));
    }

    [Test]
    [DisplayName("§3.1: $what closes the link")]
    [Arguments("another magic", "54524c58 01 01 0000")]
    [Arguments("another format", "54524c59 02 01 0000")]
    [Arguments("an unknown kind", "54524c59 01 06 0000")]
    [Arguments("a body past its limit", "54524c59 01 01 1001")]
    [Arguments("a choice of two bytes", "54524c59 01 04 0002")]
    public async Task Broken(string what, string hex) =>
        await Assert.That(Read(hex, out _, out _)).IsEqualTo(Reading.Broken);

    [Test]
    [DisplayName("§3.1: a Hello cut anywhere in its body is refused, not misread")]
    public async Task CutShort()
    {
        Read(Hello, out _, out var body);
        var read = Enumerable
            .Range(0, body.Length)
            .Where(length => Prologue.ReadHello(body.AsSpan(0, length)) is not null);

        await Assert.That(read).IsEmpty();
    }

    [Test]
    [Category(Seeds.Category)]
    [DisplayName(
        "§3.1: messages with bytes left out, said twice or changed are read or refused, and never throw"
    )]
    public async Task AnyBytes()
    {
        var ids = End.Numbered(End.FirstIds);
        byte[][] messages =
        [
            ScriptedPeer.Hex(Hello),
            ScriptedPeer.Hex(Refuse),
            Prologue.Write(1, 65_536, Limit, 5_000, ids, new SimRandom(1).Fill, out _),
            Prologue.WriteChoice(isUdp: true),
        ];
        var failures = new List<string>();
        var understood = 0;
        foreach (var seed in Seeds.Scaled(20_000))
        {
            var rng = new SimRandom(seed);
            var bytes = Garbled.Make(
                [.. messages[rng.Below(messages.Length)], .. messages[rng.Below(messages.Length)]],
                rng
            );
            try
            {
                understood += CountUnderstood(bytes, rng);
            }
            catch (Exception thrown)
            {
                failures.Add($"seed {seed}, {Convert.ToHexStringLower(bytes)}: {thrown}");
            }
        }

        await Assert.That(failures).IsEmpty();
        await Assert.That(understood).IsGreaterThan(5_000);
    }

    static int CountUnderstood(ReadOnlySpan<byte> bytes, SimRandom rng)
    {
        using var reader = new PrologueReader();
        var understood = 0;
        while (!bytes.IsEmpty)
        {
            var piece = bytes[..rng.Between(1, bytes.Length)];
            bytes = bytes[piece.Length..];
            while (!piece.IsEmpty)
            {
                var reading = reader.Read(ref piece);
                if (reading == Reading.Broken)
                    return understood;
                if (reading == Reading.Message)
                    understood += IsUnderstood(reader.Kind, reader.Body) ? 1 : 0;
            }
        }
        return understood;
    }

    static bool IsUnderstood(PrologueKind kind, Span<byte> body)
    {
        switch (kind)
        {
            case PrologueKind.Hello:
                return Prologue.ReadHello(body) is not null;
            case PrologueKind.Refuse:
                return Prologue.ReadRefusal(body) is not null;
            case PrologueKind.Choice:
                return Prologue.TryReadChoice(body, out _);
            default:
                var welcome = Prologue.ReadWelcome(body);
                welcome?.Udp?.Dispose();
                return welcome is not null;
        }
    }

    [Test]
    [DisplayName("§3.1: a Hello with $what is refused")]
    [Arguments("a build id of 65 bytes", 65, 0)]
    [Arguments("nine fingerprints", 5, 9)]
    public async Task TooMuch(string what, int buildIdBytes, int fingerprints)
    {
        byte[] body =
        [
            .. ScriptedPeer.Hex($"0001 00200000 {buildIdBytes:x4}"),
            .. Enumerable.Repeat((byte)'a', buildIdBytes),
            (byte)fingerprints,
            .. new byte[(8 * fingerprints) + 2],
        ];

        await Assert.That(Prologue.ReadHello(body)).IsNull();
    }

    [Test]
    [DisplayName(
        "§3.1, S8: a Welcome carries fresh secrets, one for each direction, that open each other's packets"
    )]
    public async Task Welcomes()
    {
        var ids = End.Numbered(End.FirstIds);
        var entropy = new EntropySource(new SimRandom(1).Fill);
        var message = Prologue.Write(1, 65_536, Limit, 5_000, ids, entropy, out var kept);
        var other = Prologue.Write(1, 65_536, Limit, 5_000, ids, entropy, out _);
        Read(Convert.ToHexString(message), out var kind, out var body, piece: 7);
        var welcome = Prologue.ReadWelcome(body);
        var up = Sealed(welcome?.Udp?.ClientSecret);
        var down = Sealed(kept?.ServerSecret);
        var ofClient = kept?.ClientSecret.Open(false);
        var ofServer = welcome?.Udp?.ServerSecret.Open(false);
        var isDownOpenToClientKey = Open(ofClient, down);
        var isUpOpen = Open(ofClient, up);
        var isDownOpen = Open(ofServer, down);

        await Assert.That(kind).IsEqualTo(PrologueKind.Welcome);
        await Assert.That(welcome?.Udp?.Ids).IsEquivalentTo(ids);
        await Assert.That(welcome?.Udp?.Port).IsEqualTo((ushort)5_000);
        await Assert.That(welcome?.SilenceLimit).IsEqualTo(Limit);
        await Assert.That((isUpOpen, isDownOpen)).IsEqualTo((Opening.Genuine, Opening.Genuine));
        await Assert.That(isDownOpenToClientKey).IsEqualTo(Opening.Forged);
        await Assert.That(body.All(one => one == 0)).IsTrue();
        await Assert.That(message.AsSpan(^64..).SequenceEqual(other.AsSpan(^64..))).IsFalse();

        static byte[] Sealed(PacketSecret? secret)
        {
            var packet = new byte[60];
            packet[0] = 0x43;
            secret?.Seal().Seal(packet, 1, 4, 0);
            return packet;
        }

        static Opening? Open(PacketOpener? opener, byte[] packet) =>
            opener?.Open(packet.ToArray(), 1, out _, out _);
    }

    [Test]
    [DisplayName(
        "§3.1: a Welcome whose server waits $milliseconds ms is read only if it may: $isRead"
    )]
    [Arguments(9_999, false)]
    [Arguments(10_000, true)]
    [Arguments(86_400_000, true)]
    [Arguments(86_400_001, false)]
    public async Task WelcomesWithinReason(int milliseconds, bool isRead)
    {
        var welcome = Prologue.ReadWelcome(
            ScriptedPeer.Hex($"0002 00010000 {milliseconds:x8} 0000")
        );

        await Assert.That(welcome is not null).IsEqualTo(isRead);
    }

    [Test]
    [DisplayName("S9: a message that was read is wiped when its reader is let go of")]
    public async Task WipedWhenLetGo()
    {
        await Assert.That(IsLeft()).IsFalse();

        static bool IsLeft()
        {
            var reader = new PrologueReader();
            ReadOnlySpan<byte> bytes = ScriptedPeer.Hex(Hello);
            reader.Read(ref bytes);
            ReadOnlySpan<byte> body = reader.Body;
            reader.Dispose();
            return body.ContainsAnyExcept((byte)0);
        }
    }

    [Test]
    [DisplayName("§3.1: what follows a message is left for the stream")]
    public async Task LeavesTheRest()
    {
        using var reader = new PrologueReader();
        ReadOnlySpan<byte> bytes = [.. Prologue.WriteStarted(), 1, 2, 3];
        var reading = reader.Read(ref bytes);
        var left = bytes.Length;

        await Assert
            .That((reading, reader.Kind, left))
            .IsEqualTo((Reading.Message, PrologueKind.Started, 3));
    }
}
