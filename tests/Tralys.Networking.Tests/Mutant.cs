using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Tralys.Networking.Tests;

readonly record struct Edit(string File, string Find, string Replace);

static class Mutant
{
    const string Prelude = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Tralys.Analyzers;

        namespace Tralys.Analyzers
        {
            [AttributeUsage(AttributeTargets.All)]
            sealed class FramePathAttribute : Attribute;
        }
        """;

    static readonly string? framework = Path.GetDirectoryName(typeof(object).Assembly.Location);
    static readonly CSharpParseOptions parse = new(LanguageVersion.Latest);
    static readonly Dictionary<string, string> sources = ReadSources();
    static readonly CSharpCompilation original = CSharpCompilation.Create(
        "Mutant",
        [
            CSharpSyntaxTree.ParseText(Prelude, parse),
            .. sources.Select(source =>
                CSharpSyntaxTree.ParseText(source.Value, parse, source.Key)
            ),
        ],
        References(),
        new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            allowUnsafe: true,
            optimizationLevel: OptimizationLevel.Release,
            nullableContextOptions: NullableContextOptions.Enable
        )
    );

    public static object? Run(
        IEnumerable<Edit> edits,
        string type,
        string method,
        params object[] arguments
    )
    {
        var compilation = original;
        foreach (var group in edits.GroupBy(edit => "source/" + edit.File))
        {
            var text = sources[group.Key];
            foreach (var edit in group)
                text = Apply(text, edit);
            var tree = compilation.SyntaxTrees.Single(tree => tree.FilePath == group.Key);
            compilation = compilation.ReplaceSyntaxTree(
                tree,
                CSharpSyntaxTree.ParseText(text, parse, group.Key)
            );
        }
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        if (!emitted.Success)
            throw new InvalidOperationException(
                string.Join(
                    '\n',
                    emitted.Diagnostics.Where(found => found.Severity == DiagnosticSeverity.Error)
                )
            );
        image.Position = 0;
        var context = new AssemblyLoadContext("Mutant", isCollectible: true);
        try
        {
            var found =
                context
                    .LoadFromStream(image)
                    .GetType(type, throwOnError: true)
                    ?.GetMethod(method, BindingFlags.Static | BindingFlags.Public)
                ?? throw new InvalidOperationException($"no {type}.{method}");
            return found.Invoke(null, arguments);
        }
        finally
        {
            context.Unload();
        }
    }

    static string Apply(string text, Edit edit)
    {
        var at = text.IndexOf(edit.Find, StringComparison.Ordinal);
        if (at < 0 || text.IndexOf(edit.Find, at + 1, StringComparison.Ordinal) >= 0)
            throw new InvalidOperationException(
                $"{edit.File} does not hold this exactly once:\n{edit.Find}"
            );
        return string.Concat(text.AsSpan(0, at), edit.Replace, text.AsSpan(at + edit.Find.Length));
    }

    static Dictionary<string, string> ReadSources()
    {
        var assembly = typeof(Mutant).Assembly;
        var read = new Dictionary<string, string>();
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.EndsWith(".cs", StringComparison.Ordinal))
                continue;
            using var stream =
                assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"no resource {name}");
            read[name.Replace('\\', '/')] = new StreamReader(stream).ReadToEnd();
        }
        return read;
    }

    static IEnumerable<MetadataReference> References() =>
        (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
            .Split(Path.PathSeparator)
            .Where(path => Path.GetDirectoryName(path) == framework)
            .Select(path => MetadataReference.CreateFromFile(path));
}
