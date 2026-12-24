namespace Tralys.Networking.Boundary;

[FramePath]
internal struct Closing(WorkerLink<Hardware> link)
{
    const long DrainsFor = 10 * Micros.Second;

    // Counted from the end of the login.
    public long DrainEndsAt { get; private set; } = Micros.Never;

    // The word to close with now. A drain that ran out of time ends as an abort.
    public CloseWord? Due(bool isUp, bool hasDelivered, long now)
    {
        if (!link.Close.IsSet)
            return null;
        if (isUp && DrainEndsAt == Micros.Never)
            DrainEndsAt = now + DrainsFor;
        if (link.Close.IsAbort || now >= DrainEndsAt)
            return link.Close.Escalate();
        return hasDelivered ? link.Close : null;
    }
}
