namespace Tralys.Networking.Speed;

internal enum TrialResult
{
    None,

    // Too little was sent to say.
    Nothing,
    Lossy,
    Policed,
}

// Tells a link that loses packets at any speed from a policer. That one drops what is over its rate, so at twice the speed it drops far more, and the other link as few as before.
[FramePath]
internal struct SpeedTrial()
{
    const int Packets = 32;
    const int LostByChance = 3;
    const double Margin = 1.5;
    const double MostShare = 0.15;
    const int LeastLost = 2;
    const int PacketsPerLoss = 80;
    const long ShortestWait = Micros.Second;
    const int WaitRoundTrips = 5;
    const int MostDoublings = 6;
    const long Longest = Micros.Second;

    long waitsUntil;
    int failures;

    // What became of the packets sent since losses first seemed a policer's.
    long countsFrom;
    int settled;
    int lost;

    long beganAt;
    long allSentAt;
    int left;
    int tried;
    int triedLost;

    public bool IsRunning { get; private set; }

    // How many of so many packets it may lose, going by what it has lost so far. What loses more than a tenth or so even then may well be a policer.
    public readonly double MostLostOf(int packets) =>
        packets * Math.Min(Margin * lost / Math.Max(settled, 1), MostShare);

    public void Await(long roundTrip, long now)
    {
        waitsUntil = now + (Math.Max(ShortestWait, WaitRoundTrips * roundTrip) << failures);
        countsFrom = now;
        settled = lost = 0;
    }

    // A policer that a slower sender keeps under drops next to nothing, and needs no trial.
    public readonly bool MayBegin(long now) =>
        now >= waitsUntil && lost >= LeastLost && lost * PacketsPerLoss >= settled;

    public void Begin(long now)
    {
        IsRunning = true;
        beganAt = now;
        allSentAt = Micros.Never;
        left = Packets;
        tried = triedLost = 0;
    }

    // True once all of it is under way.
    public bool OnSent(long roundTrip, long now)
    {
        if (!IsRunning)
            return false;
        if (allSentAt == Micros.Never && (--left == 0 || now > beganAt + Longest + roundTrip))
            allSentAt = now;
        return allSentAt < Micros.Never;
    }

    public TrialResult Count(SettledPacket packet, bool isLost)
    {
        if (!IsRunning || packet.SentAt < beganAt)
        {
            if (packet.SentAt >= countsFrom)
                (settled, lost) = (settled + 1, lost + (isLost ? 1 : 0));
            return TrialResult.None;
        }
        var isOver = packet.SentAt > allSentAt;
        if (!isOver)
            (tried, triedLost) = (tried + 1, triedLost + (isLost ? 1 : 0));
        if (triedLost > LostByChance + MostLostOf(Packets))
            return TrialResult.Policed;
        if (!isOver && tried < Packets)
            return TrialResult.None;
        return tried < Packets / 2 ? TrialResult.Nothing : TrialResult.Lossy;
    }

    public void Stop()
    {
        IsRunning = false;
        (settled, lost) = (settled + tried, lost + triedLost);
    }

    public void Fail(long roundTrip, long now)
    {
        IsRunning = false;
        failures = Math.Min(failures + 1, MostDoublings);
        Await(roundTrip, now);
    }
}
