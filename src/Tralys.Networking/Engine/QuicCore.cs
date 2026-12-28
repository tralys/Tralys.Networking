using Tralys.Networking.Boundary;
using Tralys.Networking.Packets;
using Tralys.Networking.Paths;
using Tralys.Networking.Speed;

namespace Tralys.Networking.Engine;

[FramePath]
internal sealed partial class QuicCore : SessionEngine, IPacketOutcomes
{
    const long MostFailures = 1L << 52;

    // The 5 s a client waits longer than its server, and as much again since it counts from a packet of its own.
    const long ClientAsksLonger = 10 * Micros.Second;

    readonly PacketSealer sealer;
    readonly PacketOpener opener;
    readonly PathRules paths;
    readonly SpeedControl speed;
    readonly AckTracker acks = new();
    readonly LossRecovery recovery;
    readonly SilenceMeter silence;
    readonly long silenceLimit;
    long newestUseful = -1;
    long firstReceived = Micros.Never;
    long packetsReceived;
    long packetsSent;

    // Where the peer's close came from, until it is answered there: the path in use may be the one that failed.
    Route? closedFrom;
    bool owesHandshakeDone;

    public QuicCore(CoreSetup setup)
        : base(setup, setup.PeerWindow)
    {
        sealer = setup.Sealer;
        opener = setup.Opener;
        paths = setup.Paths;
        speed = setup.Speed;
        paths.History = speed.History = Link.History;
        recovery = new LossRecovery(speed, this, setup.Entropy, setup.FirstNumber);
        silence = setup.Silence;
        silenceLimit = setup.SilenceLimit;
        At = setup.Dials ? Stage.Dialling : Stage.Open;
    }

    public LossRecovery Recovery => recovery;
    public Route Active => paths.Active;
    public bool IsSilent => silence.IsSilent;
    public CloseCode? ClosedWith =>
        Ending is SessionEnding.Owed or SessionEnding.Said or SessionEnding.GaveUp
            ? Why.Code
            : null;
    public long Forgeries => opener.Failures;
    public bool IsPathProven => paths.IsProven;

    // The server read the client's choice.
    public void Open()
    {
        At = Stage.Open;
        owesHandshakeDone = true;
        TellAddress();
        MarkUp();
    }

    void MarkUp()
    {
        Link.History.Note(Decision.UpOnUdp);
        // Whoever hears of it may ask at once what it runs on.
        WriteGauges();
        Link.MarkUp();
    }

    public bool TryChoose(long now)
    {
        if (IsOver || !paths.TryEndDial())
            return false;
        At = Stage.Chosen;
        silence.PingNow(now);
        return true;
    }

    // The loop hears of it once the peer has been told.
    public void Close(CloseWord word) => TryEnd(SessionEnding.Owed, word);

    protected override void Close(CloseWord word, long now) => Close(word);

    protected override void TellDown(long now)
    {
        if (IsOver)
            Link.MarkDown(Why);
    }

    public override long Deadline(long now)
    {
        if (IsOver)
            return closedFrom is not null ? now : Micros.Never;
        if (IsEnding || paths.OwesProbe(now))
            return now;
        var smoothed = recovery.RoundTrip.Smoothed;
        if (!paths.IsProven)
            return paths.Deadline(smoothed);
        if (recovery.ProbesDue > 0 || SendsAck(now) || (HasRoom && OwesControl))
            return now;
        var at = Math.Min(recovery.Deadline, Sending.Lag.Deadline);
        if (!WithholdsAcks)
            at = Math.Min(at, acks.DueAt);
        if (MayPing)
            at = Math.Min(at, silence.PingAt);
        if (IsOpen)
            at = Math.Min(at, Math.Min(silence.Deadline(smoothed), GivesUpAt));
        at = Math.Min(at, Math.Min(paths.Deadline(smoothed), DrainEndsAt));
        return HasRoom && Sending.TryPeek(out _) ? Math.Min(at, Math.Max(now, speed.OpensAt)) : at;
    }

    bool HasRoom => recovery.InFlight + ShortPacket.Datagram <= speed.Window;

    // A small one takes no room in the window. A full one does, and a small one in its place would be answered and hide that full ones are not. Once silent it goes anyway: what the silence took fills the window until an ack comes.
    bool MayPing =>
        At != Stage.Dialling && (recovery.HasFullSizeArrived || HasRoom || silence.IsSilent);

    // A client that still got small acks would never look for a path that carries full packets.
    bool WithholdsAcks => IsServer && silence.IsSilent && !recovery.HasFullSizeArrived;

    bool SendsAck(long now) => acks.IsDue(now) && !WithholdsAcks;

    public override void OnDeadline(long now)
    {
        if (IsOver)
            return;
        recovery.OnDeadline(now);
        var smoothed = recovery.RoundTrip.Smoothed;
        if (IsOpen && silence.Judge(now, smoothed))
            FallSilent(now);
        if (IsOpen && now >= GivesUpAt)
        {
            GiveUp();
            return;
        }
        paths.OnTime(smoothed, now);
        JudgeLag(silence.IsSilent, now);
    }

    long GivesUpAt => Math.Min(silence.GivesUpAt, SleepEndsAt(silence.IsSilent));

    void GiveUp()
    {
        var word = CloseWord.Abort(CloseCode.SilentTooLong, DownCause.Timeout);
        if (TryEnd(SessionEnding.GaveUp, word))
            Link.MarkDown(Why);
    }

    // The device says its network changed, so there is no reason to wait for silence.
    public void OnNetworkChanged(long now, Decision why = Decision.NetworkReported)
    {
        if (IsOver || !IsOpen)
            return;
        Link.History.Note(why);
        recovery.DistrustPath();
        silence.Declare(now);
        FallSilent(now);
        JudgeLag(silence.IsSilent, now);
    }

    public override void OnResumed(bool runsRarely) => recovery.OnPaused(runsRarely);

    public override void WriteGauges()
    {
        if (!IsOpen)
            return;
        var gauges = WriteGauges(recovery.RoundTrip, isOnUdp: true);
        gauges.Sent = packetsSent;
        gauges.Lost = recovery.Lost - recovery.WronglyLost;
        gauges.Received = packetsReceived;
        gauges.Missed = Missed;
        gauges.SendRate = speed.RateOver(recovery.RoundTrip.Smoothed);
        gauges.Slowdowns = speed.Slowdowns;
    }

    long Missed
    {
        get
        {
            var numbers = opener.Largest - firstReceived + 1;
            var leftOut = (long)(numbers * LossRecovery.SkippedShare);
            return packetsReceived == 0 ? 0 : Math.Max(0, numbers - packetsReceived - leftOut);
        }
    }

    // What goes on telling a peer that may not have heard of the close. Null when the peer closed first, or when nobody was ever there.
    public ClosedSession? TakeClosed(long now)
    {
        if (Ending is not (SessionEnding.Said or SessionEnding.GaveUp))
            return null;
        var isAnybodyThere = Ending == SessionEnding.Said;
        Ending = SessionEnding.HandedOver;
        var number = recovery.TakeNumber(now);
        recovery.LetGo();
        return new ClosedSession(
            new ClosedSetup
            {
                Sealer = sealer,
                Opener = opener,
                Paths = paths,
                Reason = Why.Code,
                NextNumber = number,
                IsServer = IsServer,
                Now = now,
                TellsEvery = isAnybodyThere ? recovery.RoundTrip.Timeout : Micros.Never,
                KeptFor = ClientAsksLonger + (IsServer && isAnybodyThere ? silenceLimit : 0),
            }
        );
    }

    void Look(long now)
    {
        LookAtLink(now);
        CloseOnceDue(hasDelivered: Sending.Confirmed == Link.End, now);
    }

    void FallSilent(long now)
    {
        Link.SetSilent(true);
        paths.OnSilent(now);
    }

    void Move(PathMove? move, long now)
    {
        if (move is not { } made)
            return;
        if (made.IsFirst)
        {
            recovery.OnFirstPath(made.FirstRoundTrip);
            TellAddress();
            return;
        }
        silence.OnHeardElsewhere(now);
        OnAnswered(now - made.FirstRoundTrip);
        recovery.Move(made, now);
        if (!made.KeepsEstimates)
            Sending.Lag.StartOver();
        TellAddress();
        if (!IsServer || silence.IsSilent)
            silence.PingNow(now);
    }

    // A client that has not chosen UDP may yet stay on TLS, where it has another address.
    void TellAddress()
    {
        if (IsServer && IsOpen)
            Link.SetAddress(new PeerAddress(paths.Active.Remote));
    }

    void IPacketOutcomes.OnAcknowledged(in PacketContent content)
    {
        foreach (var piece in content.Pieces)
            Sending.OnConfirmed(piece);
        if (content.Report is { } report)
            acks.OnReported(report);
        if (content.IsAnswer)
            paths.OnAnswerHeard();
        if (content.IdSequence >= 0)
            paths.OnIdAcknowledged(content.IdSequence);
    }

    void IPacketOutcomes.OnLost(in PacketContent content)
    {
        foreach (var piece in content.Pieces)
            Sending.OnLost(piece);
        if (content.Limit >= 0)
            Receiving.OnLimitLost(content.Limit);
        if (content.BlockedAt >= 0)
            Sending.OnBlockedLost(content.BlockedAt);
        if (content.IdSequence >= 0)
            paths.OnIdLost(content.IdSequence);
        owesHandshakeDone |= content.IsHandshakeDone;
    }

    public override void Dispose()
    {
        base.Dispose();
        if (Ending == SessionEnding.HandedOver)
            return;
        paths.ReleaseIds();
        sealer.Dispose();
        opener.Dispose();
    }
}
