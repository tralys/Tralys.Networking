using System.Runtime.CompilerServices;

namespace Tralys.Networking.Tests.Boundary.Checker;

sealed unsafe class StateSet
{
    long[] hashes = new long[1 << 14];
    int[] parents = new int[1 << 14];
    ushort[] steps = new ushort[1 << 14];
    int[] table = new int[1 << 15];

    public int Count { get; private set; }

    public (int Parent, int Step) this[int index] => (parents[index], steps[index]);

    public int Add(byte* packed, int length, int parent, int step, out bool isNew)
    {
        var hash = Hash(packed, length);
        var slot = SlotOf(hash);
        while (table[slot] != 0)
        {
            if (hashes[table[slot] - 1] == hash)
            {
                isNew = false;
                return table[slot] - 1;
            }
            slot = (slot + 1) & (table.Length - 1);
        }
        if (Count == hashes.Length)
        {
            Array.Resize(ref hashes, Count * 2);
            Array.Resize(ref parents, Count * 2);
            Array.Resize(ref steps, Count * 2);
        }
        hashes[Count] = hash;
        parents[Count] = parent;
        steps[Count] = (ushort)step;
        table[slot] = ++Count;
        isNew = true;
        if (Count * 2L > table.Length)
            Rehash();
        return Count - 1;
    }

    int SlotOf(long hash) => (int)(hash >>> 20) & (table.Length - 1);

    void Rehash()
    {
        table = new int[table.Length * 2];
        for (var i = 0; i < Count; i++)
        {
            var slot = SlotOf(hashes[i]);
            while (table[slot] != 0)
                slot = (slot + 1) & (table.Length - 1);
            table[slot] = i + 1;
        }
    }

    static long Hash(byte* at, int length)
    {
        var hash = 0x9E3779B97F4A7C15UL ^ (ulong)length;
        for (; length >= 8; at += 8, length -= 8)
            hash = Digest.Mix(hash ^ Unsafe.ReadUnaligned<ulong>(at), 0xE7037ED1A0B428DBUL);
        var rest = 0UL;
        for (var i = 0; i < length; i++)
            rest |= (ulong)at[i] << (8 * i);
        hash = Digest.Mix(hash ^ rest, 0x8EBC6AF09C88C6E3UL);
        return (long)Digest.Mix(hash, 0x589965CC75374CC3UL);
    }
}

sealed unsafe class StateQueue
{
    const int PageBytes = 1 << 20;

    readonly Queue<(byte[] Page, int Used)> full = new();
    readonly Stack<byte[]> spare = new();
    byte[] writing = new byte[PageBytes];
    int written;
    byte[] reading = [];
    int readable;
    int read;

    public void Push(byte* packed, int length)
    {
        if (written + length + sizeof(int) > PageBytes)
        {
            full.Enqueue((writing, written));
            StartPage();
        }
        Unsafe.WriteUnaligned(ref writing[written], length);
        new ReadOnlySpan<byte>(packed, length).CopyTo(writing.AsSpan(written + sizeof(int)));
        written += length + sizeof(int);
    }

    public bool TryPop(byte* target)
    {
        if (read == readable)
        {
            if (reading.Length > 0)
                spare.Push(reading);
            if (full.TryDequeue(out var page))
            {
                (reading, readable) = page;
            }
            else
            {
                (reading, readable) = (writing, written);
                StartPage();
            }
            read = 0;
            if (readable == 0)
                return false;
        }
        var length = Unsafe.ReadUnaligned<int>(ref reading[read]);
        reading.AsSpan(read + sizeof(int), length).CopyTo(new Span<byte>(target, length));
        read += length + sizeof(int);
        return true;
    }

    void StartPage()
    {
        writing = spare.TryPop(out var page) ? page : new byte[PageBytes];
        written = 0;
    }
}
