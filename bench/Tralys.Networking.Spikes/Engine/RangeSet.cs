namespace Tralys.Networking.Spikes.Engine;

sealed class RangeSet
{
    long[] starts = new long[8];
    long[] ends = new long[8];

    public int Count { get; private set; }
    public long Total { get; private set; }

    public long Start(int index) => starts[index];

    public long End(int index) => ends[index];

    public void Clear()
    {
        Count = 0;
        Total = 0;
    }

    public bool Contains(long value)
    {
        for (var i = Count - 1; i >= 0; i--)
        {
            if (value >= ends[i])
                return false;
            if (value >= starts[i])
                return true;
        }
        return false;
    }

    public void Add(long from, long to)
    {
        if (from >= to)
            return;
        var first = Count;
        while (first > 0 && ends[first - 1] >= from)
            first--;
        var last = first;
        while (last < Count && starts[last] <= to)
        {
            from = Math.Min(from, starts[last]);
            to = Math.Max(to, ends[last]);
            Total -= ends[last] - starts[last];
            last++;
        }
        if (last == first)
            Insert(first);
        else
            RemoveSlots(first + 1, last - first - 1);
        starts[first] = from;
        ends[first] = to;
        Total += to - from;
    }

    public void Remove(long from, long to)
    {
        var i = Count;
        while (i > 0 && ends[i - 1] > from)
            i--;
        while (i < Count && starts[i] < to)
        {
            var (start, end) = (starts[i], ends[i]);
            Total -= Math.Min(end, to) - Math.Max(start, from);
            if (start < from && end > to)
            {
                Insert(i + 1);
                ends[i] = from;
                starts[i + 1] = to;
                ends[i + 1] = end;
                return;
            }
            if (start < from)
            {
                ends[i] = from;
                i++;
            }
            else if (end > to)
            {
                starts[i] = to;
                return;
            }
            else
            {
                RemoveSlots(i, 1);
            }
        }
    }

    public bool FirstMissing(long from, long to, out long start, out long end)
    {
        start = from;
        end = to;
        for (var i = 0; i < Count && start < to; i++)
        {
            if (ends[i] <= start)
                continue;
            if (starts[i] > start)
            {
                end = Math.Min(to, starts[i]);
                return true;
            }
            start = ends[i];
        }
        return start < to;
    }

    void Insert(int index)
    {
        if (Count == starts.Length)
        {
            Array.Resize(ref starts, Count * 2);
            Array.Resize(ref ends, Count * 2);
        }
        Array.Copy(starts, index, starts, index + 1, Count - index);
        Array.Copy(ends, index, ends, index + 1, Count - index);
        Count++;
    }

    void RemoveSlots(int index, int count)
    {
        if (count == 0)
            return;
        Array.Copy(starts, index + count, starts, index, Count - index - count);
        Array.Copy(ends, index + count, ends, index, Count - index - count);
        Count -= count;
    }
}
