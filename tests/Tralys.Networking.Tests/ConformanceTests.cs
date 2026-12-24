using System.Text.RegularExpressions;

namespace Tralys.Networking.Tests;

public partial class ConformanceTests
{
    [GeneratedRegex(@"`(\w+Tests)\.(\w+)`")]
    private static partial Regex Named();

    static string Read(string resource)
    {
        using var stream =
            typeof(ConformanceTests).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"no resource {resource}");
        return new StreamReader(stream).ReadToEnd();
    }

    [Test]
    [DisplayName("Every test that docs/conformance.md names exists")]
    public async Task NamesExist()
    {
        var tests = typeof(ConformanceTests)
            .Assembly.GetTypes()
            .SelectMany(type => type.GetMethods().Select(method => $"{type.Name}.{method.Name}"))
            .ToHashSet();
        var judges = typeof(ConformanceTests)
            .Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("judge/", StringComparison.Ordinal))
            .ToDictionary(name => name["judge/".Length..], Read);
        var named = Named().Matches(Read("conformance")).ToList();
        var missing = named
            .Where(match =>
                judges.TryGetValue(match.Groups[1].Value, out var judge)
                    ? !judge.Contains($" {match.Groups[2].Value}(", StringComparison.Ordinal)
                    : !tests.Contains($"{match.Groups[1].Value}.{match.Groups[2].Value}")
            )
            .Select(match => match.Value);

        await Assert.That(named.Count).IsGreaterThan(80);
        await Assert.That(missing).IsEmpty();
    }
}
