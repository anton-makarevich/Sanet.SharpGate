using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;

namespace Sanet.SharpGate;

internal sealed class ProjectEvaluation(
    IReadOnlyList<string> compileItems,
    IReadOnlySet<string> defineConstants,
    bool implicitUsings)
{
    public IReadOnlyList<string> CompileItems { get; } = compileItems;

    public IReadOnlySet<string> DefineConstants { get; } = defineConstants;

    public bool ImplicitUsings { get; } = implicitUsings;
}

internal sealed class ProjectEvaluationException(string message) : Exception(message);

internal static class MsBuildProjectEvaluator
{
    private static readonly string[] Properties =
    [
        "DefineConstants",
        "TargetFramework",
        "TargetFrameworks",
        "ImplicitUsings"
    ];

    public static ProjectEvaluation Evaluate(string rootDirectory, string projectFile)
    {
        var projectPath = Path.GetFullPath(
            Path.Combine(rootDirectory, projectFile.Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(projectPath))
        {
            return new ProjectEvaluation(
                EnumerateLegacySources(rootDirectory, Path.GetDirectoryName(projectPath) ?? rootDirectory),
                new HashSet<string>(StringComparer.Ordinal),
                false);
        }

        var evaluation = EvaluateWithMsBuild(rootDirectory, projectPath, projectFile, targetFramework: null);
        if (evaluation.CompileItems.Count == 0 && !UsesSdkOrExplicitCompileItems(projectPath))
        {
            return new ProjectEvaluation(
                EnumerateLegacySources(
                    rootDirectory,
                    Path.GetDirectoryName(projectPath) ?? rootDirectory),
                evaluation.DefineConstants,
                evaluation.ImplicitUsings);
        }

        return evaluation;
    }

    private static ProjectEvaluation EvaluateWithMsBuild(
        string rootDirectory,
        string projectPath,
        string projectFile,
        string? targetFramework)
    {
        var arguments = new List<string>
        {
            "msbuild",
            projectPath,
            "-nologo",
            "-verbosity:quiet",
            $"-getProperty:{string.Join(',', Properties)}",
            "-getItem:Compile"
        };
        if (!string.IsNullOrEmpty(targetFramework))
        {
            arguments.Add($"-p:TargetFramework={targetFramework}");
        }

        var result = Run("dotnet", arguments, rootDirectory);
        if (result.ExitCode != 0)
        {
            var details = (result.StandardOutput + result.StandardError).Trim();
            throw new ProjectEvaluationException(
                $"MSBuild evaluation failed for '{projectFile}': {details}");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(FindJsonPayload(result.StandardOutput));
        }
        catch (JsonException exception)
        {
            throw new ProjectEvaluationException(
                $"MSBuild returned unreadable evaluation output for '{projectFile}': {exception.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            var properties = root.TryGetProperty("Properties", out var propertiesElement)
                ? propertiesElement
                : default;
            var currentTargetFramework = ReadProperty(properties, "TargetFramework");
            var targetFrameworks = ReadProperty(properties, "TargetFrameworks");
            if (string.IsNullOrEmpty(currentTargetFramework)
                && !string.IsNullOrEmpty(targetFrameworks))
            {
                var firstTargetFramework = targetFrameworks
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(firstTargetFramework)
                    && !string.Equals(firstTargetFramework, targetFramework, StringComparison.Ordinal))
                {
                    return EvaluateWithMsBuild(
                        rootDirectory,
                        projectPath,
                        projectFile,
                        firstTargetFramework);
                }
            }

            var compileItems = new SortedSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("Items", out var items)
                && items.TryGetProperty("Compile", out var compile)
                && compile.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in compile.EnumerateArray())
                {
                    var fullPath = item.TryGetProperty("FullPath", out var fullPathElement)
                        ? fullPathElement.GetString()
                        : item.TryGetProperty("Identity", out var identityElement)
                            ? identityElement.GetString()
                            : null;
                    if (string.IsNullOrWhiteSpace(fullPath)) continue;

                    var resolved = Path.GetFullPath(
                        Path.IsPathRooted(fullPath)
                            ? fullPath
                            : Path.Combine(Path.GetDirectoryName(projectPath) ?? rootDirectory, fullPath));
                    var relative = Program.NormalizePath(Path.GetRelativePath(rootDirectory, resolved));
                    if (relative.StartsWith("..", StringComparison.Ordinal)) continue;
                    compileItems.Add(relative);
                }
            }

            var defineConstants = new HashSet<string>(StringComparer.Ordinal);
            foreach (var symbol in ReadProperty(properties, "DefineConstants")
                         .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (IsIdentifier(symbol)) defineConstants.Add(symbol);
            }

            var implicitUsings = ReadProperty(properties, "ImplicitUsings")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(value => string.Equals(value, "enable", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

            return new ProjectEvaluation([.. compileItems], defineConstants, implicitUsings);
        }
    }

    private static string FindJsonPayload(string output)
    {
        var trimmed = output.Trim();
        if (trimmed.StartsWith('{')) return trimmed;
        var start = trimmed.IndexOf('{');
        return start >= 0 ? trimmed[start..] : trimmed;
    }

    private static string ReadProperty(JsonElement properties, string name) =>
        properties.ValueKind == JsonValueKind.Object
        && properties.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static bool IsIdentifier(string value)
    {
        if (value.Length == 0 || !(char.IsLetter(value[0]) || value[0] == '_')) return false;
        return value.All(character => char.IsLetterOrDigit(character) || character == '_');
    }

    private static bool UsesSdkOrExplicitCompileItems(string projectPath)
    {
        try
        {
            var document = XDocument.Load(projectPath);
            var root = document.Root;
            if (root is null) return false;
            if (root.Attribute("Sdk") is not null) return true;
            if (root.Descendants().Any(element =>
                    element.Name.LocalName is "Import" or "Compile"))
            {
                return true;
            }

            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static List<string> EnumerateLegacySources(string rootDirectory, string projectDirectory)
    {
        if (!Directory.Exists(projectDirectory)) return [];

        var files = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories))
        {
            var relativeToProject = Path.GetRelativePath(projectDirectory, path);
            var segments = relativeToProject.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(segment => segment is "bin" or "obj")) continue;

            var relative = Program.NormalizePath(Path.GetRelativePath(rootDirectory, path));
            if (relative.StartsWith("..", StringComparison.Ordinal)) continue;
            files.Add(relative);
        }

        return [.. files];
    }

    private static ProcessResult Run(string file, IReadOnlyList<string> arguments, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = workingDirectory
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new ProjectEvaluationException(
                $"could not start '{file}' for MSBuild evaluation: {exception.Message}");
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return new ProcessResult(
            process.ExitCode,
            stdoutTask.GetAwaiter().GetResult(),
            stderrTask.GetAwaiter().GetResult());
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
}

internal sealed class BaselineSnapshot : IDisposable
{
    private readonly string _zipPath;

    private BaselineSnapshot(string root, string zipPath)
    {
        Root = root;
        _zipPath = zipPath;
    }

    public string Root { get; }

    public static BaselineSnapshot Create(string repoRoot, string baseRef)
    {
        var identifier = Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetTempPath(), $"sharpgate-baseline-{identifier}");
        var zipPath = Path.Combine(Path.GetTempPath(), $"sharpgate-baseline-{identifier}.zip");
        try
        {
            Directory.CreateDirectory(root);
            var result = RunGit(
                repoRoot,
                ["archive", "--format=zip", "--output", zipPath, baseRef]);
            if (result.ExitCode != 0)
            {
                var details = (result.StandardError + result.StandardOutput).Trim();
                throw new ProjectEvaluationException(
                    $"could not export baseline revision '{baseRef}': {details}");
            }

            ZipFile.ExtractToDirectory(zipPath, root);
            return new BaselineSnapshot(root, zipPath);
        }
        catch
        {
            TryDelete(root);
            TryDeleteFile(zipPath);
            throw;
        }
    }

    public void Dispose()
    {
        TryDelete(Root);
        TryDeleteFile(_zipPath);
    }

    private static ProcessResult RunGit(string repoRoot, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = repoRoot
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return new ProcessResult(
            process.ExitCode,
            stdoutTask.GetAwaiter().GetResult(),
            stderrTask.GetAwaiter().GetResult());
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"WARNING: could not remove baseline snapshot {directory}: {exception.Message}");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"WARNING: could not remove baseline archive {path}: {exception.Message}");
        }
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
}

internal sealed class AnalysisContext : IDisposable
{
    private readonly Dictionary<string, ProjectEvaluation> _currentEvaluations = new(StringComparer.Ordinal);
    private readonly Dictionary<(string BaseRef, string Project), ProjectEvaluation> _baselineEvaluations = new();
    private readonly Dictionary<string, BaselineSnapshot> _snapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RoslynProjectCompilation> _currentCompilations = new(StringComparer.Ordinal);
    private readonly Dictionary<(string BaseRef, string Project), RoslynProjectCompilation> _baselineCompilations = new();

    public AnalysisContext(string repoRoot)
    {
        RepoRoot = repoRoot;
    }

    public string RepoRoot { get; }

    public ProjectEvaluation EvaluateCurrent(string project)
    {
        var key = Program.NormalizePath(project);
        if (!_currentEvaluations.TryGetValue(key, out var evaluation))
        {
            evaluation = MsBuildProjectEvaluator.Evaluate(RepoRoot, key);
            _currentEvaluations[key] = evaluation;
        }

        return evaluation;
    }

    public ProjectEvaluation EvaluateBaseline(string baseRef, string project)
    {
        var key = (baseRef, Program.NormalizePath(project));
        if (!_baselineEvaluations.TryGetValue(key, out var evaluation))
        {
            var snapshot = GetSnapshot(baseRef);
            var projectPath = Path.Combine(
                snapshot.Root,
                key.Item2.Replace('/', Path.DirectorySeparatorChar));
            evaluation = File.Exists(projectPath)
                ? MsBuildProjectEvaluator.Evaluate(snapshot.Root, key.Item2)
                : new ProjectEvaluation(
                    [],
                    new HashSet<string>(StringComparer.Ordinal),
                    false);
            _baselineEvaluations[key] = evaluation;
        }

        return evaluation;
    }

    public string GetBaselineRoot(string baseRef) => GetSnapshot(baseRef).Root;

    public RoslynProjectCompilation GetCurrentCompilation(string project)
    {
        var key = Program.NormalizePath(project);
        if (!_currentCompilations.TryGetValue(key, out var compilation))
        {
            compilation = RoslynProjectCompilation.Create(RepoRoot, EvaluateCurrent(key));
            _currentCompilations[key] = compilation;
        }

        return compilation;
    }

    public RoslynProjectCompilation GetBaselineCompilation(string baseRef, string project)
    {
        var key = (baseRef, Program.NormalizePath(project));
        if (!_baselineCompilations.TryGetValue(key, out var compilation))
        {
            compilation = RoslynProjectCompilation.Create(
                GetBaselineRoot(baseRef),
                EvaluateBaseline(baseRef, key.Item2));
            _baselineCompilations[key] = compilation;
        }

        return compilation;
    }

    public void Dispose()
    {
        foreach (var snapshot in _snapshots.Values)
        {
            snapshot.Dispose();
        }

        _snapshots.Clear();
    }

    private BaselineSnapshot GetSnapshot(string baseRef)
    {
        if (!_snapshots.TryGetValue(baseRef, out var snapshot))
        {
            snapshot = BaselineSnapshot.Create(RepoRoot, baseRef);
            _snapshots[baseRef] = snapshot;
        }

        return snapshot;
    }
}
