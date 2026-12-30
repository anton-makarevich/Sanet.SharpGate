using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Sanet.SharpGate;

internal static class RoslynReferences
{
    private static readonly Lazy<IReadOnlyList<MetadataReference>> SharedReferences = new(CreateReferences);

    public static IReadOnlyList<MetadataReference> References => SharedReferences.Value;

    public static CSharpCompilation CreateCompilation(string assemblyName, IEnumerable<SyntaxTree> trees) =>
        CSharpCompilation.Create(
            assemblyName,
            trees,
            References,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: true,
                concurrentBuild: false));

    private static IReadOnlyList<MetadataReference> CreateReferences()
    {
        var paths = new SortedSet<string>(StringComparer.Ordinal)
        {
            typeof(object).Assembly.Location
        };
        var trustedPlatformAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrEmpty(trustedPlatformAssemblies))
        {
            foreach (var path in trustedPlatformAssemblies.Split(Path.PathSeparator))
            {
                var fileName = Path.GetFileName(path);
                if (fileName.StartsWith("System.", StringComparison.Ordinal)
                    || fileName is "System.dll" or "mscorlib.dll" or "netstandard.dll")
                {
                    paths.Add(path);
                }
            }
        }

        return paths
            .Where(File.Exists)
            .Select(path => MetadataReference.CreateFromFile(path))
            .ToList();
    }
}

internal sealed class RoslynProjectCompilation
{
    private static readonly string[] DefaultImplicitUsingsLines =
    [
        "global using System;",
        "global using System.Collections.Generic;",
        "global using System.IO;",
        "global using System.Linq;",
        "global using System.Net.Http;",
        "global using System.Threading;",
        "global using System.Threading.Tasks;"
    ];

    private RoslynProjectCompilation(
        CSharpParseOptions parseOptions,
        IReadOnlySet<string> preprocessorSymbols,
        IReadOnlyDictionary<string, SyntaxTree> trees,
        CSharpCompilation compilation)
    {
        ParseOptions = parseOptions;
        PreprocessorSymbols = preprocessorSymbols;
        Trees = trees;
        Compilation = compilation;
    }

    public CSharpParseOptions ParseOptions { get; }

    public IReadOnlySet<string> PreprocessorSymbols { get; }

    public IReadOnlyDictionary<string, SyntaxTree> Trees { get; }

    public CSharpCompilation Compilation { get; }

    public static RoslynProjectCompilation Create(
        string rootDirectory,
        ProjectEvaluation evaluation)
    {
        var symbols = evaluation.DefineConstants
            .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var parseOptions = new CSharpParseOptions(
            LanguageVersion.Preview,
            preprocessorSymbols: symbols);
        var trees = new Dictionary<string, SyntaxTree>(StringComparer.Ordinal);
        var allTrees = new List<SyntaxTree>();
        foreach (var file in evaluation.CompileItems)
        {
            var path = Path.Combine(rootDirectory, file.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) continue;

            string source;
            try
            {
                source = File.ReadAllText(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new ProjectEvaluationException(
                    $"could not read compile item '{file}': {exception.Message}");
            }

            var tree = CSharpSyntaxTree.ParseText(
                SourceText.From(source),
                parseOptions,
                path: file);
            trees[file] = tree;
            allTrees.Add(tree);
        }

        var globalUsings = GlobalUsingsLines(evaluation);
        if (globalUsings.Count > 0)
        {
            allTrees.Add(
                CSharpSyntaxTree.ParseText(
                    SourceText.From(string.Join('\n', globalUsings)),
                    parseOptions,
                    path: "<global-usings>.cs"));
        }

        var compilation = RoslynReferences.CreateCompilation(
            "SharpGateProjectAnalysis",
            allTrees);
        return new RoslynProjectCompilation(
            parseOptions,
            new HashSet<string>(symbols, StringComparer.Ordinal),
            trees,
            compilation);
    }

    public static IReadOnlyList<string> GlobalUsingsLines(ProjectEvaluation evaluation)
    {
        var lines = new List<string>();
        foreach (var item in evaluation.Usings)
        {
            if (string.IsNullOrWhiteSpace(item.Name)) continue;

            if (!string.IsNullOrWhiteSpace(item.Alias))
            {
                lines.Add($"global using {item.Alias} = {item.Name};");
            }
            else if (item.Static)
            {
                lines.Add($"global using static {item.Name};");
            }
            else
            {
                lines.Add($"global using {item.Name};");
            }
        }

        if (lines.Count == 0 && evaluation.ImplicitUsings)
        {
            lines.AddRange(DefaultImplicitUsingsLines);
        }

        return lines;
    }

    public CSharpCompilation AddExtraFile(string path, string source, out SyntaxTree tree)
    {
        tree = CSharpSyntaxTree.ParseText(
            SourceText.From(source),
            ParseOptions,
            path: path);
        return Compilation.AddSyntaxTrees(tree);
    }
}
