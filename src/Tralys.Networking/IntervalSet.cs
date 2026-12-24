namespace Tralys.Networking;

[FramePath]
internal sealed class IntervalSet
{
    Interval[] items = new Interval[4];

    public int Count { get; private set; }

    public Interval this[int index] => items[index];

    public long Total
    {
        get
        {
            var total = 0L;
            for (var i = 0; i < Count; i++)
                total += items[i].Length;
            return total;
        }
    }

    public bool Touches(long start, long end)
    {
        var index = FirstEndingFrom(start);
        return index < Count && items[index].Start <= end;
    }

    public void Add(long start, long end)
    {
        if (start >= end)
            return;
        var first = FirstEndingFrom(start);
        var last = first;
        while (last < Count && items[last].Start <= end)
        {
            start = Math.Min(start, items[last].Start);
            end = Math.Max(end, items[last].End);
            last++;
        }
        Splice(first, last - first, 1);
        items[first] = new Interval(start, end);
    }

    public void Remove(long start, long end)
    {
        var first = FirstEndingFrom(start);
        var last = first;
        while (last < Count && items[last].Start < end)
            last++;
        if (last == first)
            return;
        var left = new Interval(items[first].Start, start);
        var right = new Interval(end, items[last - 1].End);
        var keepsLeft = left.Length > 0;
        var keepsRight = right.Length > 0;
        Splice(first, last - first, (keepsLeft ? 1 : 0) + (keepsRight ? 1 : 0));
        if (keepsLeft)
            items[first++] = left;
        if (keepsRight)
            items[first] = right;
    }

    public bool TryFirstGap(long start, long end, out Interval gap)
    {
        for (var index = FirstEndingFrom(start); index < Count && items[index].Start < end; index++)
        {
            if (items[index].Start > start)
            {
                gap = new Interval(start, items[index].Start);
                return true;
            }
            start = items[index].End;
        }
        gap = new Interval(start, end);
        return start < end;
    }

    int FirstEndingFrom(long value)
    {
        var low = 0;
        var high = Count;
        while (low < high)
        {
            var middle = (low + high) >> 1;
            if (items[middle].End >= value)
                high = middle;
            else
                low = middle + 1;
        }
        return low;
    }

    void Splice(int index, int removed, int added)
    {
        var count = Count - removed + added;
        if (count > items.Length)
            Array.Resize(ref items, items.Length * 2);
        Array.Copy(items, index + removed, items, index + added, Count - index - removed);
        Count = count;
    }
}
