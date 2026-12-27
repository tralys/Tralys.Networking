namespace Tralys.Networking.Boundary;

// Readings for the application. Nothing here is decided by them, so a stale one does no harm.
[FramePath]
internal sealed class LinkGauges
{
    long roundTrip;
    long lowestRoundTrip;
    long variation;
    long sent;
    long lost;
    long received;
    long missed;
    long bytesSent;
    long bytesReceived;
    long sendRate;
    long slowdowns;
    bool isOnUdp;

    public long RoundTrip
    {
        get => Volatile.Read(ref roundTrip);
        set => Volatile.Write(ref roundTrip, value);
    }
    public long LowestRoundTrip
    {
        get => Volatile.Read(ref lowestRoundTrip);
        set => Volatile.Write(ref lowestRoundTrip, value);
    }
    public long Variation
    {
        get => Volatile.Read(ref variation);
        set => Volatile.Write(ref variation, value);
    }
    public long Sent
    {
        get => Volatile.Read(ref sent);
        set => Volatile.Write(ref sent, value);
    }
    public long Lost
    {
        get => Volatile.Read(ref lost);
        set => Volatile.Write(ref lost, value);
    }
    public long Received
    {
        get => Volatile.Read(ref received);
        set => Volatile.Write(ref received, value);
    }
    public long Missed
    {
        get => Volatile.Read(ref missed);
        set => Volatile.Write(ref missed, value);
    }
    public long BytesSent
    {
        get => Volatile.Read(ref bytesSent);
        set => Volatile.Write(ref bytesSent, value);
    }
    public long BytesReceived
    {
        get => Volatile.Read(ref bytesReceived);
        set => Volatile.Write(ref bytesReceived, value);
    }
    public long SendRate
    {
        get => Volatile.Read(ref sendRate);
        set => Volatile.Write(ref sendRate, value);
    }
    public long Slowdowns
    {
        get => Volatile.Read(ref slowdowns);
        set => Volatile.Write(ref slowdowns, value);
    }
    public bool IsOnUdp
    {
        get => Volatile.Read(ref isOnUdp);
        set => Volatile.Write(ref isOnUdp, value);
    }
}
