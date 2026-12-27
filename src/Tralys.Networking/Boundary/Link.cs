using System.Runtime.InteropServices;

namespace Tralys.Networking.Boundary;

// In this order: a link only ever moves on.
internal enum LinkEnding
{
    Open,
    Shut,
    Doomed,
    Down,
}

internal sealed class Link<TMemory> : IShared
    where TMemory : struct, IMemory
{
    const int RoomBytes = 16 * 1024;

    public LoopLine FromLoop;
    public QuietLine FromAnyone;
    public WorkerLine FromWorker;
    public RefCell<Block> First;
    public RefCell<Link<TMemory>> NextMarked;
    public RefCell<PeerAddress> Address;
    public RefCell<History> History;

    public Link(int number, Lane<TMemory> lane, int cap = int.MaxValue)
    {
        Number = number;
        Lane = lane;
        Cap = cap;
        TMemory.Register(this);
        TMemory.Name(ref FromLoop.Published, "published", number);
        TMemory.Name(ref FromAnyone.Close, "close", number);
        TMemory.Name(ref FromAnyone.Admitted, "admitted", number);
        TMemory.Name(ref FromWorker.Sent, "sent", number);
        TMemory.Name(ref FromWorker.Released, "released", number);
        TMemory.Name(ref FromWorker.Health, "health", number);
        TMemory.Name(ref FromWorker.DownAfter, "downAfter", number);
        TMemory.Name(ref FromWorker.IsMarked, "isMarked", number);
        TMemory.NamePlain(ref FromWorker.DownWhy, "downWhy", number);
        TMemory.NamePlain(ref First, "first", number);
        TMemory.NamePlain(ref NextMarked, "nextMarked", number);
        TMemory.Name(ref Address, "address", number);
        TMemory.NamePlain(ref History, "history", number);
    }

    public int Id { get; set; }

    // Whatever the endpoint wants to find again when the loop hears of this link.
    public object? Owner { get; set; }
    public LinkGauges Gauges { get; } = new();

    public int Number { get; }
    public Lane<TMemory> Lane { get; }

    // The loop's, but any thread may ask how a connection is doing.
    long appended;
    volatile LinkEnding ending;
    bool isUp;

    public long Appended
    {
        get => Volatile.Read(ref appended);
        set => Volatile.Write(ref appended, value);
    }
    public long Flushed { get; set; }
    public long ReleasedSeen { get; set; }
    public long Cap { get; set; }
    public Block? Head { get; set; }
    public Block? Tail { get; set; }
    public long HeadEnd { get; set; }
    public int TailUsed { get; set; }
    public int Held { get; set; }

    public int OpenIndex = -1;
    public int DirtyIndex = -1;
    public LinkEnding Ending
    {
        get => ending;
        set => ending = value;
    }
    public bool IsUp
    {
        get => Volatile.Read(ref isUp);
        set => Volatile.Write(ref isUp, value);
    }
    public bool IsBehind { get; set; }
    public bool IsSilent { get; set; }
    public bool IsDue { get; set; }
    public bool IsAdmitted { get; set; }
    public PeerAddress? AddressSeen { get; set; }
    public Link<TMemory>? NextDue { get; set; }
    public long DownPosition { get; set; }

    public int Room
    {
        get
        {
            var sent = TMemory.Read(ref FromWorker.Sent);
            var unsent = Appended - sent;
            return Flushed == sent && unsent < RoomBytes
                ? int.MaxValue
                : (int)Math.Max(0, RoomBytes - unsent);
        }
    }

    // Any thread. The first reason stays, and a later abort only hurries it.
    [FramePath]
    public void RequestClose(CloseWord word)
    {
        var was = new CloseWord(TMemory.CompareExchange(ref FromAnyone.Close, word.Value, 0));
        if (was.IsSet)
        {
            if (!word.IsAbort || was.IsAbort)
                return;
            TMemory.CompareExchange(ref FromAnyone.Close, was.Escalate().Value, was.Value);
        }
        Lane.Bell.Ring();
    }

    [FramePath]
    public void Admit(long cap)
    {
        if (IsAdmitted || Ending == LinkEnding.Down)
            return;
        IsAdmitted = true;
        Cap = cap;
        TMemory.Write(ref FromAnyone.Admitted, 1);
        Lane.Bell.Ring();
    }

    [StructLayout(LayoutKind.Sequential, Size = 128)]
    public struct LoopLine
    {
        public Cell Published;
    }

    [StructLayout(LayoutKind.Sequential, Size = 128)]
    public struct QuietLine
    {
        public Cell Close;
        public Cell Admitted;
    }

    [StructLayout(LayoutKind.Sequential, Size = 192)]
    public struct WorkerLine
    {
        public Cell Sent;
        public Cell Released;
        public Cell Health;
        public Cell DownAfter;
        public Cell DownWhy;
        public Cell IsMarked;
    }
}
