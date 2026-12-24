namespace Tralys.Networking.Engine;

[FramePath]
internal struct PacketBudget(long now)
{
    const long Each = Micros.Second / 4_000;
    const long Burst = 8_000 * Each;
    const int FramesPerPacket = 16;
    const int MessagesPerPacket = 4 * FramesPerPacket;

    long spentUntil = now - Burst;
    long uncharged;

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
    public void ChargeFrames(long frames) => spentUntil += frames / FramesPerPacket * Each;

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
            spentUntil = Math.Max(spentUntil, now - Burst) + (packets * Each);
    }
}
