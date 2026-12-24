namespace Tralys.Networking.Boundary;

[FramePath]
internal sealed class Doorbell<TMemory>
    where TMemory : struct, IMemory
{
    const long Idle = 0;
    const long Rung = 1;
    const long Parked = 2;
    const long Woken = 3;

    readonly Signal signal = new();
    Cell state;

    public Doorbell(string name, int owner)
    {
        TMemory.Name(ref state, name, owner, Idle);
        TMemory.Name(signal, name, owner);
    }

    public void Ring()
    {
        if (TMemory.Exchange(ref state, Rung) == Parked)
            TMemory.Post(signal);
    }

    // For whoever says elsewhere what is new. A ring that waits to be taken stays one, but is written again: only a write shows the owner what came before it.
    public void Wake()
    {
        var was = TMemory.Read(ref state);
        while (true)
        {
            var seen = TMemory.CompareExchange(ref state, was == Rung ? Rung : Woken, was);
            if (seen == was)
                break;
            was = seen;
        }
        if (was == Parked)
            TMemory.Post(signal);
    }

    // Taken before looking for work. A plain write here could pass the reads that look for it, and lose the ring. True for a ring, false for a wake.
    public bool Take()
    {
        if (TMemory.Read(ref state) is not (Rung or Woken))
            return false;
        return TMemory.Exchange(ref state, Idle) == Rung;
    }

    public void Park(int milliseconds)
    {
        var was = TMemory.CompareExchange(ref state, Parked, Idle);
        if (was == Parked)
            throw new InvalidOperationException("two threads park on one doorbell");
        if (was != Idle)
            return;
        try
        {
            TMemory.Wait(signal, milliseconds);
        }
        catch (ThreadInterruptedException)
        {
            TMemory.CompareExchange(ref state, Idle, Parked);
            throw;
        }
        TMemory.CompareExchange(ref state, Idle, Parked);
    }
}
