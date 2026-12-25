using System.Globalization;

namespace Tralys.Networking.Tests;

// Which seeds the seeded tests run: the same ones every time, unless the environment names others.
static class Seeds
{
    public const string Category = "Seeded";

    const int Usual = 1_000;

    static readonly ulong? first = Environment.GetEnvironmentVariable("TRALYS_FIRST_SEED")
        is { Length: > 0 } given
        ? ulong.Parse(given, CultureInfo.InvariantCulture)
        : null;

    public static int Count { get; } =
        int.TryParse(Environment.GetEnvironmentVariable("TRALYS_SEEDS"), out var count)
            ? count
            : Usual;

    public static bool AreUsual => first is null;

    // As many times `usual` as `TRALYS_SEEDS` is a thousand.
    public static ulong[] Scaled(int usual, ulong usuallyFrom = 0) =>
        Range(usual * Math.Max(1, Count / Usual), usuallyFrom);

    public static ulong[] Range(int count, ulong usuallyFrom = 0)
    {
        var from = first ?? usuallyFrom;
        return [.. Enumerable.Range(0, count).Select(i => from + (ulong)i)];
    }
}
