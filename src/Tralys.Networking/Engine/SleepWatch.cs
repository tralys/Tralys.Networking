namespace Tralys.Networking.Engine;

// Whether a client slept past its server's patience (M6). The running clock counts next to nothing of a sleep, so each moment has its lead beside it: how far the calendar was ahead of that clock.
[FramePath]
internal struct SleepWatch(long serverWaits)
{
    const long AnswersWithin = 3 * Micros.Second;

    // Less is a calendar being set right, or a pause that M5 may ignore.
    const long ShortestSleep = Micros.Second;

    // When the newest of what the peer has answered was sent.
    long heardAt = Micros.Never;
    long heardLead;

    // Only an answer to something sent since is news. What waited through a sleep would pass for a sign of life after it.
    long askedAt = Micros.Never;
    long askedLead;

    // The last leap of the calendar since then: what was sent after it was not slept through.
    long leaptAt = Micros.Never;
    long leaptLead;
    long newestLead;

    public long GivesUpAt { get; private set; } = Micros.Never;

    public bool HasLeapt { get; private set; }

    public void OnAnswered(long sentAt)
    {
        if (sentAt < askedAt)
            return;
        (heardAt, heardLead) = (sentAt, sentAt < leaptAt ? askedLead : leaptLead);
        askedAt = GivesUpAt = Micros.Never;
    }

    // True when the peer may have let go since it was last heard, and has only so long left to answer.
    public bool Look(long calendar, bool isOpen, long now)
    {
        var lead = calendar - now;
        HasLeapt = heardAt < Micros.Never && Math.Abs(lead - newestLead) > ShortestSleep;
        if (askedAt == Micros.Never)
            Ask(now, lead);
        else if (HasLeapt)
            (leaptAt, leaptLead) = (now, lead);
        newestLead = lead;
        if (heardAt == Micros.Never)
            (heardAt, heardLead) = (now, lead);
        var slept = lead - heardLead;
        if (
            !isOpen
            || GivesUpAt < Micros.Never
            || slept <= ShortestSleep
            || now - heardAt + slept <= serverWaits
        )
            return false;
        Ask(now, lead);
        GivesUpAt = now + AnswersWithin;
        return true;
    }

    void Ask(long now, long lead) => (askedAt, askedLead, leaptAt) = (now, lead, Micros.Never);
}
