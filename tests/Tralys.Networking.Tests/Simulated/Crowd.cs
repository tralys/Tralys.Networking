using System.Buffers.Binary;
using Tralys.Networking.Testing;
using Tralys.Networking.Tests.Endpoints;

namespace Tralys.Networking.Tests.Simulated;

// 400 clients, 25 at a time, that come, talk, move, have trouble with their network and leave, as the seed has it.
sealed class Crowd : IDisposable
{
    const int Visits = 400;
    const int AtOnce = 25;
    const int UpHeader = 8;
    const int DownHeader = 4;

    const uint Drained = 1;
    const uint Aborted = 2;
    const uint SentAway = 3;
    const uint Closing = 4;

    // After this long a drain ends as an abort, with the same reason.
    static readonly TimeSpan drainsFor = TimeSpan.FromSeconds(10);

    static readonly SimPath wifi = new() { Delay = TimeSpan.FromMilliseconds(20) };

    static readonly SimPath mobile = new()
    {
        Delay = TimeSpan.FromMilliseconds(50),
        Jitter = TimeSpan.FromMilliseconds(20),
        LossPercent = 3,
        TwicePercent = 1,
    };

    readonly SimRandom rng;
    readonly SimPlace place;
    readonly List<Visitor> visitors = [];
    readonly Dictionary<int, Visitor> byNumber = [];
    readonly List<Seat> here = [];

    public Crowd(ulong seed)
    {
        rng = new SimRandom(seed);
        place = new SimPlace(
            seed,
            options => options with { Workers = 2, UdpPorts = [0, 0], ResetKey = new byte[32] }
        )
        {
            KeepsHeard = false,
            OnServer = OnServer,
        };
    }

    public int Ups { get; private set; }
    public int Received { get; private set; }
    public long TimedOut => place.Server.Stats.TimedOut;

    // One client. What it has said and read is counted at both ends.
    sealed class Visitor(int number, SimGuest guest, SimPath path)
    {
        public int Number { get; } = number;
        public SimGuest Guest { get; } = guest;

        // What its network is like without trouble.
        public SimPath Path { get; set; } = path;
        public Seat? Seat { get; set; }
        public int Said { get; set; }
        public int Read { get; set; }
        public int Looked { get; set; }
        public TimeSpan? DrainedAt { get; set; }
    }

    // The server's end of one, which knows whose it is once it has read a message.
    sealed class Seat(Connection connection)
    {
        public Connection Connection { get; } = connection;
        public Visitor? Visitor { get; set; }
        public int Said { get; set; }
        public int Read { get; set; }
        public TimeSpan? DrainedAt { get; set; }
    }

    public void Run()
    {
        while (byNumber.Count < Visits)
        {
            if (visitors.Count < AtOnce)
                Arrive();
            foreach (var seat in here)
                if (rng.Chance(60))
                    Tell(seat);
            foreach (var visitor in visitors.ToList())
                Act(visitor);
            if (rng.Chance(2) && here.Count > 0)
                SendAway(here[0]);
            if (rng.Chance(1))
                place.Time.Pause(TimeSpan.FromMilliseconds(rng.Between(300, 20_000)));
            Pass(TimeSpan.FromMilliseconds(200));
        }
        Rest();
        Close();
    }

    void Arrive()
    {
        var path = rng.Chance(50) ? wifi : mobile with { PassesUdp = rng.Chance(80) };
        var visitor = new Visitor(byNumber.Count, place.Connect(path), path);
        byNumber.Add(visitor.Number, visitor);
        visitors.Add(visitor);
    }

    void Tell(Seat seat)
    {
        var message = new byte[DownHeader + rng.Below(3_000)];
        BinaryPrimitives.WriteInt32LittleEndian(message, seat.Said);
        if (seat.Connection.Append(message))
            seat.Said++;
    }

    void SendAway(Seat seat)
    {
        if (!seat.Connection.IsOpen)
            return;
        seat.Connection.Close(SentAway, CloseMode.Drain);
        seat.DrainedAt = place.Now;
    }

    void Act(Visitor visitor)
    {
        var (guest, connection) = (visitor.Guest, visitor.Guest.Connection);
        if (connection.IsOpen && rng.Chance(50))
            Say(visitor);
        MeetTrouble(visitor);
        switch (rng.Below(400))
        {
            case 0 or 1:
                guest.Device.Roam(visitor.Path = rng.Chance(50) ? wifi : mobile);
                guest.Client.OnNetworkChanged();
                break;
            case 2:
                guest.Device.Remap();
                break;
            case 3 or 4 when connection.IsOpen:
                connection.Close(Drained, CloseMode.Drain);
                visitor.DrainedAt = place.Now;
                break;
            case 5:
                connection.Close(Aborted, CloseMode.Abort);
                visitor.DrainedAt = null;
                break;
            case 6 or 7:
                Leave(visitor);
                return;
        }
        if (guest.IsDown)
            Leave(visitor);
    }

    void Say(Visitor visitor)
    {
        var message = new byte[UpHeader + rng.Below(400)];
        BinaryPrimitives.WriteInt32LittleEndian(message, visitor.Number);
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(4), visitor.Said);
        if (visitor.Guest.Connection.Append(message))
            visitor.Said++;
    }

    void MeetTrouble(Visitor visitor)
    {
        var device = visitor.Guest.Device;
        if (device.Path != visitor.Path)
        {
            if (rng.Chance(4))
                device.Path = visitor.Path;
        }
        else if (rng.Below(200) == 0)
        {
            device.Path = rng.Below(3) switch
            {
                0 => visitor.Path with { IsUp = false },
                1 => visitor.Path with { PassesUdp = false },
                _ => visitor.Path with { LargestPacket = rng.Between(100, 1_199) },
            };
        }
    }

    void Leave(Visitor visitor)
    {
        place.Remove(visitor.Guest);
        visitors.Remove(visitor);
    }

    // Long enough for whoever has not found its server again to be Down.
    void Rest()
    {
        foreach (var visitor in visitors)
            visitor.Guest.Device.Path = visitor.Path;
        Pass(TimeSpan.FromSeconds(25));
        foreach (var seat in here)
            if (
                seat is { Connection.IsOpen: true, Visitor: { } visitor }
                && visitor.Guest.Connection.IsOpen
            )
                Require(
                    seat.Read == visitor.Said && visitor.Read == seat.Said,
                    $"client {visitor.Number} has nothing in its way, and {seat.Read} of {visitor.Said} came up, {visitor.Read} of {seat.Said} down"
                );
    }

    void Close()
    {
        place.Server.BeginDrain(Closing, drainsFor);
        var took = place.Until(() => place.Server.IsDrained);
        Require(took <= drainsFor + TimeSpan.FromMilliseconds(100), $"drained after {took}");
        Require(here.Count == 0, $"{here.Count} connections are not Down");
        foreach (var visitor in visitors.ToList())
            Leave(visitor);
        place.Pass(TimeSpan.FromSeconds(30));
        Require(place.Server.Held == (0, 0, 0, 0, 0), $"still held: {place.Server.Held}");
    }

    void Pass(TimeSpan time)
    {
        place.Pass(time);
        foreach (var visitor in visitors)
            for (; visitor.Looked < visitor.Guest.Heard.Count; visitor.Looked++)
                OnClient(visitor, visitor.Guest.Heard[visitor.Looked]);
    }

    void OnClient(Visitor visitor, Heard heard)
    {
        if (heard.Kind == ReceivedKind.Message)
            Require(
                BinaryPrimitives.ReadInt32LittleEndian(heard.Bytes) == visitor.Read++,
                $"a message to client {visitor.Number} is out of place"
            );
        // What is left of a closed session outlasts every client that may look for it.
        Require(
            heard is not { Kind: ReceivedKind.Down, Cause: DownCause.Forgotten },
            $"client {visitor.Number} was forgotten by a server that never restarted"
        );
        if (
            heard is { Kind: ReceivedKind.Down, Cause: DownCause.PeerReason, Reason: SentAway }
            && visitor.Seat is { } seat
            && place.Now - seat.DrainedAt < drainsFor
        )
            Require(
                visitor.Read == seat.Said,
                $"client {visitor.Number} was sent away before it had everything"
            );
    }

    void OnServer(Heard heard)
    {
        var connection = heard.Connection;
        switch (heard.Kind)
        {
            case ReceivedKind.Up:
                Require(connection.Tag is null, "a second Up");
                Ups++;
                here.Add(new Seat(connection));
                connection.Tag = here[^1];
                if (rng.Chance(90))
                    connection.Admit();
                break;
            case ReceivedKind.Message when connection.Tag is Seat seat:
                Received++;
                var visitor = byNumber[BinaryPrimitives.ReadInt32LittleEndian(heard.Bytes)];
                Require(
                    (seat.Visitor ??= visitor) == visitor
                        && BinaryPrimitives.ReadInt32LittleEndian(heard.Bytes.AsSpan(4))
                            == seat.Read++,
                    $"a message from client {visitor.Number} is out of place"
                );
                visitor.Seat = seat;
                break;
            case ReceivedKind.Down when connection.Tag is Seat seat:
                Require(here.Remove(seat), "a second Down");
                if (
                    heard is { Cause: DownCause.PeerReason, Reason: Drained }
                    && seat.Visitor is { } gone
                    && place.Now - gone.DrainedAt < drainsFor
                )
                    Require(
                        seat.Read == gone.Said,
                        $"client {gone.Number} said goodbye before all it had said was there"
                    );
                break;
        }
    }

    static void Require(bool holds, string otherwise)
    {
        if (!holds)
            throw new InvalidOperationException(otherwise);
    }

    public void Dispose() => place.Dispose();
}
