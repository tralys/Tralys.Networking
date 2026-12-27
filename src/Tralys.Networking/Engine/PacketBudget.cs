namespace Tralys.Networking.Engine;

[FramePath]
internal struct PacketBudget
{
    const int FramesPerPacket = 16;
    const int MessagesPerPacket = 4 * FramesPerPacket;

    readonly long each;
    readonly long burst;
    long spentUntil;
    long uncharged;

    public PacketBudget(long now, int perSecond = 4_000, int atOnce = 8_000)
    {
        each = Micros.Second / perSecond;
        burst = atOnce * each;
        spentUntil = now - burst;
    }

    // On a link that delivers in order nothing can be dropped: whoever reads it waits until then.
    public readonly long RestsUntil(long now) => spentUntil >= now ? spentUntil + 1 : now;

    public bool TrySpend(long now)
    {
        if (spentUntil >= now)
            return false;
        Spend(1, now);
        return true;
    }

    // Reading costs by the frame, and an honest packet never holds this many.
    public void ChargeFrames(long frames) => spentUntil += frames / FramesPerPacket * each;

    // A loop that is behind takes them a few at a time, and few of them must not pass for none.
    public void ChargeMessages(long messages, long now)
    {
        uncharged += messages;
        Spend(uncharged / MessagesPerPacket, now);
        uncharged %= MessagesPerPacket;
    }

    void Spend(long packets, long now)
    {
        if (packets > 0)
            spentUntil = Math.Max(spentUntil, now - burst) + (packets * each);
    }
}
