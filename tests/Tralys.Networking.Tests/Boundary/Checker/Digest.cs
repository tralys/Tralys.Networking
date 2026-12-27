using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using Tralys.Networking.Boundary;

namespace Tralys.Networking.Tests.Boundary.Checker;

static class Digest
{
    const ulong Null = 0xABCDEF;
    const ulong Seen = 1UL << 32;

    static readonly ConcurrentDictionary<Type, FieldInfo[]> privateFields = new();

    [ThreadStatic]
    static List<ulong>? words;

    [ThreadStatic]
    static Dictionary<object, int>? visited;

    public static UInt128 Of(int place, int thread, object?[] roots)
    {
        words ??= [];
        visited ??= new(ReferenceEqualityComparer.Instance);
        words.Clear();
        visited.Clear();
        words.Add(((ulong)place << 8) | (uint)thread);
        foreach (var root in roots)
            Walk(root, words, visited);
        var a = 0x9E3779B97F4A7C15UL;
        var b = 0xC2B2AE3D27D4EB4FUL;
        foreach (var word in words)
        {
            a = Mix(a ^ word, 0xE7037ED1A0B428DBUL);
            b = Mix(b + word, 0x8EBC6AF09C88C6E3UL) ^ word;
        }
        return new UInt128(a, b);
    }

    public static ulong Mix(ulong a, ulong b)
    {
        var high = Math.BigMul(a ^ 0xA0761D6478BD642FUL, b, out ulong low);
        return high ^ low;
    }

    static void Walk(object? value, List<ulong> into, Dictionary<object, int> seen)
    {
        switch (value)
        {
            case null:
                into.Add(Null);
                return;
            case bool flag:
                into.Add(flag ? 3UL : 2UL);
                return;
            case int number:
                into.Add((ulong)number);
                return;
            case long number:
                into.Add((ulong)number);
                return;
            case ulong number:
                into.Add(number);
                return;
            case double number:
                into.Add(BitConverter.DoubleToUInt64Bits(number));
                return;
            case byte or sbyte or short or ushort or uint or char:
                into.Add((ulong)value.GetHashCode());
                return;
            case Enum choice:
                into.Add(Convert.ToUInt64(choice));
                return;
        }
        var type = value.GetType();
        if (type.IsPrimitive)
            throw new InvalidOperationException($"a digest of {type} is missing");
        if (!type.IsValueType)
        {
            if (seen.TryGetValue(value, out var number))
            {
                into.Add((ulong)number + Seen);
                return;
            }
            seen[value] = seen.Count;
        }
        if (value is IEnumerable items)
        {
            var count = 0UL;
            foreach (var item in items)
            {
                Walk(item, into, seen);
                count++;
            }
            into.Add(count);
            return;
        }
        foreach (var field in privateFields.GetOrAdd(type, PrivateFields))
            Walk(field.GetValue(value), into, seen);
    }

    static FieldInfo[] PrivateFields(Type type)
    {
        const BindingFlags all =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var fields = new List<FieldInfo>();
        for (var at = type; at is not null; at = at.BaseType)
            fields.AddRange(at.GetFields(all | BindingFlags.DeclaredOnly));
        return [.. fields.Where(field => !IsShared(field.FieldType))];
    }

    static bool IsShared(Type type) =>
        type == typeof(Cell)
        || type == typeof(Signal)
        || type == typeof(Region)
        || type == typeof(History)
        || type == typeof(string)
        || type.Name.StartsWith("RefCell", StringComparison.Ordinal)
        || type.Name.EndsWith("Line", StringComparison.Ordinal)
        || type.Name == "Storage"
        || type.IsAssignableTo(typeof(Delegate))
        || (
            type.IsArray
            && type.GetElementType()?.Name.StartsWith("Slot", StringComparison.Ordinal) == true
        );
}
