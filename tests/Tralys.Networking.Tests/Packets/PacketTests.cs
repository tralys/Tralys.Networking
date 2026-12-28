using System.Runtime.CompilerServices;
using Tralys.Networking.Packets;
using Tralys.Networking.Testing;

namespace Tralys.Networking.Tests.Packets;

public class PacketTests
{
    const int NumberAt = 9;

    static byte[] Secret => [.. Enumerable.Range(0, PacketSecret.Size).Select(i => (byte)i)];

    static byte[] Sealed(PacketSealer sealer, long number, byte flags = 0, int body = 50)
    {
        var packet = new byte[NumberAt + 2 + body + PacketKey.TagSize];
        packet.AsSpan(NumberAt + 2, body).Fill(0xAB);
        packet[0] = (byte)(HeaderFlags.Short | flags | 1);
        PacketNumber.Write(packet.AsSpan(NumberAt, 2), number);
        sealer.Seal(packet, NumberAt, 2, number);
        return packet;
    }

    [Test]
    [DisplayName("RFC 9001 A.3: the server's packet seals and opens to the published bytes")]
    public async Task WorkedPacket()
    {
        const int numberAt = 18;
        var secret = Convert.FromHexString(
            "3c199828fd139efd216c155ad844cc81fb82fa8d7446fa7d78be803acdda951b"
        );
        var plain = Convert.FromHexString(
            "c1000000010008f067a5502a4262b50040750001"
                + "02000000000600405a020000560303eefce7f7b37ba1d1632e96677825ddf739"
                + "88cfc79825df566dc5430b9a045a1200130100002e00330024001d00209d3c94"
                + "0d89690b84d08a60993c144eca684d1081287c834d5311bcf32bb9da1a002b00"
                + "020304"
        );
        const string published =
            "cf000000010008f067a5502a4262b5004075c0d95a482cd0991cd25b0aac406a"
            + "5816b6394100f37a1c69797554780bb38cc5a99f5ede4cf73c3ec2493a1839b3"
            + "dbcba3f6ea46c5b7684df3548e7ddeb9c3bf9c73cc3f3bded74b562bfb19fb84"
            + "022f8ef4cdd93795d77d06edbb7aaf2f58891850abbdca3d20398c276456cbc4"
            + "2158407dd074ee";
        var packet = new byte[plain.Length + PacketKey.TagSize];
        plain.CopyTo(packet, 0);
        new PacketSecret(secret).Seal().Seal(packet, numberAt, 2, 1);
        var sealedHex = Convert.ToHexStringLower(packet);
        var isOpen = new PacketSecret(secret)
            .Open(canEncryptTwice: false)
            .Open(packet, numberAt, out var number, out var bodyAt);

        await Assert.That(sealedHex).IsEqualTo(published);
        await Assert.That(isOpen).IsEqualTo(Opening.Genuine);
        await Assert.That((number, bodyAt)).IsEqualTo((1L, 20));
        await Assert.That(packet.AsSpan(..^PacketKey.TagSize).SequenceEqual(plain)).IsTrue();
    }

    [Test]
    [DisplayName("RFC 9000 A.2 and A.3: numbers shorten and grow back as published")]
    public async Task Numbers()
    {
        await Assert.That(PacketNumber.Size(0xac5c02, 0xabe8b3)).IsEqualTo(2);
        await Assert.That(PacketNumber.Size(0xace8fe, 0xabe8b3)).IsEqualTo(3);
        await Assert.That(PacketNumber.Read([0x9b, 0x32], 0xa82f30ea)).IsEqualTo(0xa82f9b32);
    }

    [Test]
    [DisplayName(
        "RFC 9000 §17.1: a shortened number is read right however many before it were lost, and when later ones came first"
    )]
    public async Task NumbersSurviveLoss()
    {
        var rng = new SimRandom(3);
        var wrong = 0;
        for (var i = 0; i < 100_000; i++)
        {
            var acknowledged = rng.Below(1 << 27) - 1L;
            var number = acknowledged + 1 + rng.Below(1 << rng.Between(1, 26));
            var received = acknowledged + rng.Below((int)(number - acknowledged));
            var bytes = new byte[PacketNumber.Size(number, acknowledged)];
            PacketNumber.Write(bytes, number);
            var half = 1UL << ((8 * bytes.Length) - 1);
            var later = number + 1 + (long)(rng.Next() % (half - 2));
            wrong += PacketNumber.Read(bytes, received) == number ? 0 : 1;
            wrong += PacketNumber.Read(bytes, later) == number ? 0 : 1;
        }

        await Assert.That(wrong).IsEqualTo(0);
    }

    [Test]
    [DisplayName("S9: a secret builds one sender, and a sender uses a number once")]
    public async Task NothingIsUsedTwice()
    {
        var secret = new PacketSecret(Secret);
        var sealer = secret.Seal();
        Sealed(sealer, 7);

        await Assert.That(() => secret.Seal()).Throws<InvalidOperationException>();
        await Assert.That(() => secret.Open(false)).Throws<InvalidOperationException>();
        await Assert.That(() => Sealed(sealer, 7)).Throws<InvalidOperationException>();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "bytes")]
    static extern ref byte[] MemoryOf(PacketSecret secret);

    [Test]
    [DisplayName(
        "S9: a secret's memory is wiped once it has built its sender, and when it is let go of without one"
    )]
    public async Task WipesSecrets()
    {
        var (used, unused) = (new PacketSecret(Secret), new PacketSecret(Secret));
        byte[][] memory = [MemoryOf(used), MemoryOf(unused)];
        used.Seal();
        unused.Dispose();

        await Assert.That(memory.All(bytes => bytes.All(one => one == 0))).IsTrue();
    }

    [Test]
    [DisplayName(
        "H1: a copy, a forgery and a number too old are dropped, a forgery uses up no number and is one whether its number was seen or not; encrypting twice: $isWary"
    )]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Refuses(bool isWary)
    {
        const int window = 8192;
        var sealer = new PacketSecret(Secret).Seal();
        var opener = new PacketSecret(Secret).Open(canEncryptTwice: isWary);
        if (isWary)
            opener.Open(new byte[80], NumberAt, out _, out _);

        var old = Sealed(sealer, 1);
        var edge = Sealed(sealer, 2);
        var genuine = Sealed(sealer, 9);
        var forged = genuine.ToArray();
        forged[^1] ^= 1;
        var altered = genuine.ToArray();
        altered[3] ^= 1;
        var nextKeys = Sealed(sealer, 10, HeaderFlags.KeyPhase);
        var newest = Sealed(sealer, window + 1);

        var isForgedOpen = Opens(forged.ToArray());
        var isAlteredOpen = Opens(altered);
        var isNextKeysOpen = Opens(nextKeys);
        var isGenuineOpen = Opens(genuine.ToArray());
        var isCopyOpen = Opens(genuine.ToArray());
        var seenBefore = opener.Open(forged, NumberAt, out _, out _);
        var isNewestOpen = Opens(newest);
        var isOldOpen = Opens(old);
        var isEdgeOpen = Opens(edge);

        await Assert.That(isForgedOpen || isAlteredOpen || isNextKeysOpen).IsFalse();
        await Assert.That(isGenuineOpen && isNewestOpen && isEdgeOpen).IsTrue();
        await Assert.That(isCopyOpen || isOldOpen).IsFalse();
        await Assert.That(seenBefore).IsEqualTo(Opening.Forged);
        await Assert.That(opener.Failures).IsEqualTo(isWary ? 5 : 4);

        bool Opens(byte[] packet) => opener.Open(packet, NumberAt, out _, out _) == Opening.Genuine;
    }

    [Test]
    [DisplayName(
        "H1: a packet overtaken by the next one is still new, though the window has gone round"
    )]
    public async Task Overtaken()
    {
        const int size = 8192;
        var window = new ReplayWindow();
        for (var number = 0; number < size; number++)
            window.Mark(number);
        var refused = 0;
        for (var number = size; number < 2 * size; number += 2)
        {
            window.Mark(number + 1);
            refused += window.IsNew(number) ? 0 : 1;
            window.Mark(number);
        }

        await Assert.That(refused).IsEqualTo(0);
    }

    [Test]
    [DisplayName(
        "H1: numbers passed over are still new when they arrive late, whatever the window held before"
    )]
    public async Task PassedOver()
    {
        const int size = 8192;
        var window = new ReplayWindow();
        for (var number = 0; number < size; number++)
            window.Mark(number);
        window.Mark(size + 100);
        var isLateNew = window.IsNew(size + 50);
        window.Mark((4 * size) + 200);
        var isFarLaterNew = window.IsNew((4 * size) + 100);
        var isMarkedNew = window.IsNew((4 * size) + 200);

        await Assert.That(isLateNew && isFarLaterNew).IsTrue();
        await Assert.That(isMarkedNew).IsFalse();
    }

    [Test]
    [Category(Seeds.Category)]
    [DisplayName(
        "H1: the window says what a list of every number seen would, however far it jumps"
    )]
    public async Task WindowMatchesAList()
    {
        const int size = 8192;
        var wrong = new List<string>();
        foreach (var seed in Seeds.Scaled(50, usuallyFrom: 1))
        {
            var rng = new SimRandom(seed);
            var window = new ReplayWindow();
            var seen = new HashSet<long>();
            var largest = -1L;
            for (var i = 0; i < 2_000; i++)
            {
                var number = rng.Chance(60)
                    ? largest + 1 + rng.Below(rng.Chance(10) ? 2 * size : 100)
                    : Math.Max(0, largest - rng.Below(size + 100));
                var isNew = number > largest - size && !seen.Contains(number);
                if (window.IsNew(number) != isNew)
                    wrong.Add($"seed {seed}: {number} after {largest}");
                if (!isNew)
                    continue;
                window.Mark(number);
                seen.Add(number);
                largest = Math.Max(largest, number);
            }
        }

        await Assert.That(wrong).IsEmpty();
    }

    [Test]
    [DisplayName("H1: a flood of forgeries allocates nothing, and leaves no plaintext behind")]
    public async Task Flood()
    {
        var sealer = new PacketSecret(Secret).Seal();
        var opener = new PacketSecret(Secret).Open(canEncryptTwice: true);
        var forged = Sealed(sealer, 5, body: 1_000);
        forged[^1] ^= 1;
        opener.Open(forged.ToArray(), NumberAt, out _, out _);
        var packet = new byte[forged.Length];
        var accepted = 0;
        var perCall = Allocations.PerCall(() =>
        {
            forged.CopyTo(packet, 0);
            accepted += opener.Open(packet, NumberAt, out _, out _) == Opening.Genuine ? 1 : 0;
        });

        await Assert.That(perCall).IsEqualTo(0);
        await Assert.That(accepted).IsEqualTo(0);
        await Assert
            .That(packet.AsSpan((NumberAt + 2)..^PacketKey.TagSize).ContainsAnyExcept((byte)0))
            .IsFalse();
    }
}
