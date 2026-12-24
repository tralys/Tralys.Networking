namespace Tralys.Networking;

// Where an item keeps its index in one list, -1 while it is not in it.
internal interface IPlace<in T>
{
    static abstract ref int Of(T item);
}

[FramePath]
internal sealed class SwapList<T, TPlace>
    where T : class
    where TPlace : struct, IPlace<T>
{
    readonly List<T> items = [];

    public int Count => items.Count;

    public T this[int index] => items[index];

    public void Add(T item)
    {
        if (Holds(item))
            return;
        TPlace.Of(item) = items.Count;
        items.Add(item);
    }

    public bool Remove(T item)
    {
        if (!Holds(item))
            return false;
        ref var place = ref TPlace.Of(item);
        var last = items[^1];
        items[place] = last;
        TPlace.Of(last) = place;
        place = -1;
        items.RemoveAt(items.Count - 1);
        return true;
    }

    public void Clear()
    {
        foreach (var item in items)
            TPlace.Of(item) = -1;
        items.Clear();
    }

    public List<T>.Enumerator GetEnumerator() => items.GetEnumerator();

    static bool Holds(T item) => TPlace.Of(item) >= 0;
}
