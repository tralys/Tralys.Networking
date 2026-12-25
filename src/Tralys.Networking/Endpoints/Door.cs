namespace Tralys.Networking.Endpoints;

// Called by every listener, on any thread.
internal sealed class Door(
    NetServerOptions options,
    AcceptGate gate,
    Counters counters,
    Action<Accepted> seat
)
{
    volatile bool isShut;

    public bool IsOpen => !isShut;
    public bool AsksForCertificates => options.ClientRoots is not null;
    public TimeProvider Time => options.Time;

    public Admission? TryEnter(NetAddress address, Action evict, bool hasSpoken = false) =>
        gate.TryEnter(address, evict, hasSpoken);

    public AcceptGate MakeWaitingRoom(int places)
    {
        var most = new GateLimits(places, places, places);
        return new AcceptGate(most, most, mostSeats: 0, counters, Time);
    }

    // False leaves the client to whoever brought it.
    public bool Accept(Accepted client)
    {
        if (isShut || !gate.TrySeat(client.Admission))
            return false;
        seat(client);
        return true;
    }

    public void TellWhy(string reason) => counters.TellWhy(reason);

    public void CountAcceptError() => counters.Add(Counted.AcceptErrors);

    public void Shut() => isShut = true;
}
