using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Tralys.Networking.Tests.Boundary.Checker;

sealed class Node
{
    Node[] children = [];
    long[] results = [];
    int count;

    public int Number { get; set; }
    public int Depth { get; init; }
    public int SinceCheckpoint { get; set; }
    public Node? Parent { get; init; }
    public long Result { get; init; }
    public Op Next { get; set; }
    public string? Error { get; set; }
    public object? Value { get; set; }

    public bool IsDone => Next.Kind == OpKind.Done;

    public Node? Child(long result)
    {
        for (var i = 0; i < count; i++)
            if (results[i] == result)
                return children[i];
        return null;
    }

    public void AddChild(long result, Node child)
    {
        if (count == children.Length)
        {
            Array.Resize(ref children, (count * 2) + 1);
            Array.Resize(ref results, (count * 2) + 1);
        }
        children[count] = child;
        results[count++] = result;
    }
}

struct View
{
    public Vector256<byte> Oldest;
    public ulong Writes;
    public ulong Reads;

    public static View Everything => new() { Writes = ulong.MaxValue, Reads = ulong.MaxValue };

    public byte this[int atom]
    {
        readonly get =>
            Unsafe.Add(ref Unsafe.As<Vector256<byte>, byte>(ref Unsafe.AsRef(in Oldest)), atom);
        set => Unsafe.Add(ref Unsafe.As<Vector256<byte>, byte>(ref Oldest), atom) = value;
    }

    public void Join(in View other)
    {
        JoinOldest(other);
        Writes |= other.Writes;
        Reads |= other.Reads;
    }

    public void JoinOldest(in View other) => Oldest = Vector256.Max(Oldest, other.Oldest);
}

sealed unsafe class State(int threads)
{
    public const int MostValues = 16;
    public const int MostCells = 64;
    public const int MostAtoms = 32;
    public const int MostPlains = 64;
    public const int MostBuffered = 24;
    const int LargestWord = 10;
    const int LargestView = 5 + MostAtoms + (2 * LargestWord);
    const int LargestValue = 1 + LargestWord + LargestView;
    public const int MostPacked =
        (MostAtoms * (1 + (MostValues * LargestValue)))
        + (MostPlains * LargestWord)
        + (5 * (LargestWord + LargestView));

    public readonly Node[] Threads = new Node[threads];
    public readonly long[] Memory = new long[MostCells + MostPlains];

    public readonly View[] Views = new View[threads];
    public View Fences;
    public readonly byte[] Counts = new byte[MostAtoms];
    public readonly long[] Values = new long[MostAtoms * MostValues];
    public readonly View[] Carried = new View[MostAtoms * MostValues];
    public readonly bool[] IsAttached = new bool[MostAtoms * MostValues];

    public readonly (short Location, long Value)[] Buffered = new (short, long)[
        threads * MostBuffered
    ];
    public readonly int[] BufferedCount = new int[threads];

    public void CopyFrom(State other, int atoms, int plains, bool isDotNet)
    {
        other.Threads.CopyTo(Threads.AsSpan());
        other.Memory.AsSpan(MostCells, plains).CopyTo(Memory.AsSpan(MostCells));
        if (!isDotNet)
        {
            other.Memory.AsSpan(0, atoms).CopyTo(Memory);
            other.Buffered.CopyTo(Buffered.AsSpan());
            other.BufferedCount.CopyTo(BufferedCount.AsSpan());
            return;
        }
        other.Views.CopyTo(Views.AsSpan());
        Fences = other.Fences;
        other.Counts.CopyTo(Counts.AsSpan());
        for (var atom = 0; atom < atoms; atom++)
        {
            var first = atom * MostValues;
            var count = other.Counts[atom];
            other.Values.AsSpan(first, count).CopyTo(Values.AsSpan(first));
            other.Carried.AsSpan(first, count).CopyTo(Carried.AsSpan(first));
            other.IsAttached.AsSpan(first, count).CopyTo(IsAttached.AsSpan(first));
        }
    }

    public int Pack(byte* start, int atoms, int plains, bool isDotNet)
    {
        var at = start;
        foreach (var thread in Threads)
            at = Put(at, (ulong)thread.Number);
        for (var i = 0; i < plains; i++)
            at = Put(at, ZigZag(Memory[MostCells + i]));
        if (!isDotNet)
        {
            for (var atom = 0; atom < atoms; atom++)
                at = Put(at, ZigZag(Memory[atom]));
            for (var thread = 0; thread < Threads.Length; thread++)
            {
                *at++ = (byte)BufferedCount[thread];
                for (var i = 0; i < BufferedCount[thread]; i++)
                {
                    var (location, value) = Buffered[(thread * MostBuffered) + i];
                    *at++ = (byte)location;
                    at = Put(at, ZigZag(value));
                }
            }
            return (int)(at - start);
        }
        for (var thread = 0; thread < Threads.Length; thread++)
            if (!Threads[thread].IsDone)
                at = Put(at, Views[thread], isMostlySet: true);
        at = Put(at, Fences, isMostlySet: false);
        for (var atom = 0; atom < atoms; atom++)
        {
            var first = atom * MostValues;
            *at++ = Counts[atom];
            for (var i = first; i < first + Counts[atom]; i++)
            {
                *at++ = IsAttached[i] ? (byte)1 : (byte)0;
                at = Put(at, ZigZag(Values[i]));
                at = Put(at, Carried[i], isMostlySet: false);
            }
        }
        return (int)(at - start);
    }

    public void Unpack(byte* at, List<Node> nodes, int atoms, int plains, bool isDotNet)
    {
        ulong word;
        foreach (ref var thread in Threads.AsSpan())
        {
            at = Take(at, out word);
            thread = nodes[(int)word];
        }
        for (var i = 0; i < plains; i++)
        {
            at = Take(at, out word);
            Memory[MostCells + i] = UnZigZag(word);
        }
        if (!isDotNet)
        {
            for (var atom = 0; atom < atoms; atom++)
            {
                at = Take(at, out word);
                Memory[atom] = UnZigZag(word);
            }
            for (var thread = 0; thread < Threads.Length; thread++)
            {
                BufferedCount[thread] = *at++;
                for (var i = 0; i < BufferedCount[thread]; i++)
                {
                    short location = *at++;
                    at = Take(at, out word);
                    Buffered[(thread * MostBuffered) + i] = (location, UnZigZag(word));
                }
            }
            return;
        }
        for (var thread = 0; thread < Threads.Length; thread++)
            if (Threads[thread].IsDone)
                Views[thread] = default;
            else
                at = Take(at, out Views[thread], isMostlySet: true);
        at = Take(at, out Fences, isMostlySet: false);
        for (var atom = 0; atom < atoms; atom++)
        {
            var first = atom * MostValues;
            Counts[atom] = *at++;
            for (var i = first; i < first + Counts[atom]; i++)
            {
                IsAttached[i] = *at++ != 0;
                at = Take(at, out word);
                Values[i] = UnZigZag(word);
                at = Take(at, out Carried[i], isMostlySet: false);
            }
        }
    }

    static ulong ZigZag(long value) => (ulong)((value << 1) ^ (value >> 63));

    static long UnZigZag(ulong value) => (long)(value >> 1) ^ -(long)(value & 1);

    static byte* Put(byte* at, ulong value)
    {
        for (; value >= 128; value >>= 7)
            *at++ = (byte)(value | 128);
        *at++ = (byte)value;
        return at;
    }

    static byte* Take(byte* at, out ulong value)
    {
        value = 0;
        for (var shift = 0; ; shift += 7)
        {
            var part = *at++;
            value |= (ulong)(part & 127) << shift;
            if (part < 128)
                return at;
        }
    }

    static byte* Put(byte* at, in View view, bool isMostlySet)
    {
        var mask = ~Vector256
            .Equals(view.Oldest, Vector256<byte>.Zero)
            .ExtractMostSignificantBits();
        at = Put(at, mask);
        for (; mask != 0; mask &= mask - 1)
            *at++ = view[BitOperations.TrailingZeroCount(mask)];
        at = Put(at, isMostlySet ? ~view.Writes : view.Writes);
        return Put(at, isMostlySet ? ~view.Reads : view.Reads);
    }

    static byte* Take(byte* at, out View view, bool isMostlySet)
    {
        view = default;
        at = Take(at, out ulong mask);
        for (; mask != 0; mask &= mask - 1)
            view[BitOperations.TrailingZeroCount(mask)] = *at++;
        at = Take(at, out view.Writes);
        at = Take(at, out view.Reads);
        if (isMostlySet)
        {
            view.Writes = ~view.Writes;
            view.Reads = ~view.Reads;
        }
        return at;
    }
}
