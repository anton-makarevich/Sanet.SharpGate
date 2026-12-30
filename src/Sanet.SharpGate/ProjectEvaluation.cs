using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;

namespace Sanet.SharpGate;

internal sealed class ProjectEvaluation(
    string? targetFramework,
    IReadOnlyList<string> compileItems,
    IReadOnlySet<string> defineConstants,
    bool implicitUsings,
    IReadOnlyList<ProjectUsing> usings)
{
    public static ProjectEvaluation Empty { get; } = new(
        null,
        [],
        new HashSet<string>(StringComparer.Ordinal),
        false,
        []);

    public string? TargetFramework { get; } = targetFramework;

    public IReadOnlyList<string> CompileItems { get; } = compileItems;

    public IReadOnlySet<string> DefineConstants { get; } = defineConstants;

    public bool ImplicitUsings { get; } = implicitUsings;

    public IReadOnlyList<ProjectUsing> Usings { get; } = usings;
}

internal sealed record ProjectUsing(string Name, string? Alias, bool Static);

internal sealed class ProjectEvaluationException(string message) : Exception(message);

internal static class MsBuildProjectEvaluator
{
    private const string ImplicitSymbolsTarget = "AddImplicitDefineConstants";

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
                null,
                EnumerateLegacySources(rootDirectory, Path.GetDirectoryName(projectPath) ?? rootDirectory),
                new HashSet<string>(StringComparer.Ordinal),
                false,
                []);
        }

        var design = EvaluateWithMsBuild(
            rootDirectory,
            projectPath,
            projectFile,
            targetFramework: null,
            runSymbolTargets: false);
        if (string.IsNullOrEmpty(design.Target.TargetFramework)
            && !string.IsNullOrWhiteSpace(design.TargetFrameworks))
        {
            throw new ProjectEvaluationException(
                $"multi-target projects are not supported: '{projectFile}' defines TargetFrameworks "
                + $"'{design.TargetFrameworks}'. SharpGate intentionally supports single-target projects only.");
        }

        var evaluation = string.IsNullOrEmpty(design.Target.TargetFramework)
            ? design.Target
            : EvaluateWithMsBuild(
                rootDirectory,
                projectPath,
                projectFile,
                design.Target.TargetFramework,
                runSymbolTargets: true).Target;
        return ApplyLegacyFallback(rootDirectory, projectPath, evaluation);
    }

    public static void Restore(string rootDirectory, string projectFile)
    {
        var projectPath = Path.GetFullPath(
            Path.Combine(rootDirectory, projectFile.Replace('/', Path.DirectorySeparatorChar)));
        var result = Run("dotnet", ["restore", projectPath, "--verbosity", "quiet"], rootDirectory);
        if (result.ExitCode != 0)
        {
            var details = (result.StandardOutput + result.StandardError).Trim();
            throw new ProjectEvaluationException(
                $"MSBuild restore failed for '{projectFile}': {details}");
        }
    }

    private static EvaluationResult EvaluateWithMsBuild(
        string rootDirectory,
        string projectPath,
        string projectFile,
        string? targetFramework,
        bool runSymbolTargets)
    {
        var arguments = new List<string>
        {
            "msbuild",
            projectPath,
            "-nologo",
            "-verbosity:quiet"
        };
        if (runSymbolTargets)
        {
            arguments.Add($"-target:{ImplicitSymbolsTarget}");
        }

        arguments.Add($"-getProperty:{string.Join(',', Properties)}");
        arguments.Add("-getItem:Compile,Using");
        if (!string.IsNullOrEmpty(targetFramework))
        {
            arguments.Add($"-p:TargetFramework={targetFramework}");
        }

        var result = Run("dotnet", arguments, rootDirectory);
        if (result.ExitCode != 0 && runSymbolTargets && IsMissingSymbolTarget(result))
        {
            return EvaluateWithMsBuild(
                rootDirectory,
                projectPath,
                projectFile,
                targetFramework,
                runSymbolTargets: false);
        }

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
            var compileItems = ReadCompileItems(root, rootDirectory, projectPath);
            var defineConstants = ReadDefineConstants(properties);
            var implicitUsings = ReadImplicitUsings(properties);
            var usings = ReadUsings(root);
            var target = new ProjectEvaluation(
                string.IsNullOrEmpty(currentTargetFramework) ? targetFramework : currentTargetFramework,
                compileItems,
                defineConstants,
                implicitUsings,
                usings);
            return new EvaluationResult(target, targetFrameworks);
        }
    }

    private static List<string> ReadCompileItems(
        JsonElement root,
        string rootDirectory,
        string projectPath)
    {
        var compileItems = new SortedSet<string>(StringComparer.Ordinal);
        if (!root.TryGetProperty("Items", out var items)
            || !items.TryGetProperty("Compile", out var compile)
            || compile.ValueKind != JsonValueKind.Array)
        {
            return [.. compileItems];
        }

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

        return [.. compileItems];
    }

    private static HashSet<string> ReadDefineConstants(JsonElement properties)
    {
        var defineConstants = new HashSet<string>(StringComparer.Ordinal);
        foreach (var symbol in ReadProperty(properties, "DefineConstants")
                     .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (IsIdentifier(symbol)) defineConstants.Add(symbol);
        }

        return defineConstants;
    }

    private static bool ReadImplicitUsings(JsonElement properties) =>
        ReadProperty(properties, "ImplicitUsings")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(value => string.Equals(value, "enable", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

    private static List<ProjectUsing> ReadUsings(JsonElement root)
    {
        var usings = new List<ProjectUsing>();
        if (!root.TryGetProperty("Items", out var items)
            || !items.TryGetProperty("Using", out var usingItems)
            || usingItems.ValueKind != JsonValueKind.Array)
        {
            return usings;
        }

        var seen = new HashSet<ProjectUsing>();
        foreach (var item in usingItems.EnumerateArray())
        {
            var name = item.TryGetProperty("Identity", out var identity)
                ? identity.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(name)) continue;

            var alias = ReadMetadata(item, "Alias");
            var isStatic = string.Equals(ReadMetadata(item, "Static"), "true", StringComparison.OrdinalIgnoreCase);
            var usingItem = new ProjectUsing(
                name.Trim(),
                string.IsNullOrWhiteSpace(alias) ? null : alias.Trim(),
                isStatic);
            if (seen.Add(usingItem)) usings.Add(usingItem);
        }

        return usings;
    }

    private static string ReadMetadata(JsonElement item, string name)
    {
        if (item.ValueKind != JsonValueKind.Object) return string.Empty;
        if (item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? string.Empty;
        }

        foreach (var property in item.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString() ?? string.Empty;
            }
        }

        return string.Empty;
    }

    private static bool IsMissingSymbolTarget(ProcessResult result)
    {
        var details = result.StandardOutput + result.StandardError;
        return details.Contains("MSB4057", StringComparison.Ordinal)
               && details.Contains(ImplicitSymbolsTarget, StringComparison.Ordinal);
    }

    private static ProjectEvaluation ApplyLegacyFallback(
        string rootDirectory,
        string projectPath,
        ProjectEvaluation evaluation)
    {
        if (evaluation.CompileItems.Count == 0 && !UsesSdkOrExplicitCompileItems(projectPath))
        {
            return new ProjectEvaluation(
                evaluation.TargetFramework,
                EnumerateLegacySources(rootDirectory, Path.GetDirectoryName(projectPath) ?? rootDirectory),
                evaluation.DefineConstants,
                evaluation.ImplicitUsings,
                evaluation.Usings);
        }

        return evaluation;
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

    private sealed record EvaluationResult(ProjectEvaluation Target, string TargetFrameworks);

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
}

internal sealed class BaselineSnapshot : IDisposable
{
    private readonly string _indexPath;

    private BaselineSnapshot(string root, string indexPath)
    {
        Root = root;
        _indexPath = indexPath;
    }

    public string Root { get; }

    public static BaselineSnapshot Create(string repoRoot, string baseRef)
    {
        var identifier = Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetTempPath(), $"sharpgate-baseline-{identifier}");
        var indexPath = Path.Combine(Path.GetTempPath(), $"sharpgate-baseline-{identifier}.index");
        try
        {
            Directory.CreateDirectory(root);
            var environment = new Dictionary<string, string?> { ["GIT_INDEX_FILE"] = indexPath };
            var readTree = RunGit(repoRoot, ["read-tree", baseRef], environment);
            if (readTree.ExitCode != 0)
            {
                var details = (readTree.StandardError + readTree.StandardOutput).Trim();
                throw new ProjectEvaluationException(
                    $"could not read baseline revision '{baseRef}': {details}");
            }

            var prefix = Path.GetFullPath(root).Replace('\\', '/').TrimEnd('/') + "/";
            var checkout = RunGit(
                repoRoot,
                ["checkout-index", "--all", "--force", $"--prefix={prefix}"],
                environment);
            if (checkout.ExitCode != 0)
            {
                var details = (checkout.StandardError + checkout.StandardOutput).Trim();
                throw new ProjectEvaluationException(
                    $"could not export baseline revision '{baseRef}': {details}");
            }

            return new BaselineSnapshot(root, indexPath);
        }
        catch
        {
            TryDelete(root);
            TryDeleteFile(indexPath);
            throw;
        }
    }

    public void Dispose()
    {
        TryDelete(Root);
        TryDeleteFile(_indexPath);
    }

    private static ProcessResult RunGit(
        string repoRoot,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?>? environment = null)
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

        foreach (var (name, value) in environment ?? new Dictionary<string, string?>())
        {
            if (value is null)
            {
                startInfo.Environment.Remove(name);
            }
            else
            {
                startInfo.Environment[name] = value;
            }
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
            Console.Error.WriteLine($"WARNING: could not remove baseline file {path}: {exception.Message}");
        }
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
}

internal sealed class WorkingTreeSnapshot : IDisposable
{
    private WorkingTreeSnapshot(string root)
    {
        Root = root;
    }

    public string Root { get; }

    public static WorkingTreeSnapshot Create(string repoRoot)
    {
        var root = Path.Combine(Path.GetTempPath(), $"sharpgate-working-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(root);
            var result = RunGit(
                repoRoot,
                ["ls-files", "-z", "--cached", "--others", "--exclude-standard"]);
            if (result.ExitCode != 0)
            {
                var details = (result.StandardError + result.StandardOutput).Trim();
                throw new ProjectEvaluationException(
                    $"could not snapshot the working tree: {details}");
            }

            foreach (var file in result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var sourcePath = Path.Combine(
                    repoRoot,
                    file.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(sourcePath)) continue;
                var targetPath = Path.Combine(
                    root,
                    file.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? root);
                File.Copy(sourcePath, targetPath, overwrite: true);
            }

            return new WorkingTreeSnapshot(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDelete(root);
            throw new ProjectEvaluationException(
                $"could not snapshot the working tree: {exception.Message}");
        }
        catch
        {
            TryDelete(root);
            throw;
        }
    }

    public void Dispose() => TryDelete(Root);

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
            Console.Error.WriteLine($"WARNING: could not remove working tree snapshot {directory}: {exception.Message}");
        }
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
}

internal sealed class AnalysisContext : IDisposable
{
    private readonly Dictionary<string, ProjectEvaluation> _currentEvaluations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProjectEvaluation> _isolatedCurrentEvaluations = new(StringComparer.Ordinal);
    private readonly Dictionary<(string BaseRef, string Project), ProjectEvaluation> _baselineEvaluations = new();
    private readonly Dictionary<string, BaselineSnapshot> _snapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RoslynProjectCompilation> _currentCompilations = new(StringComparer.Ordinal);
    private readonly Dictionary<(string BaseRef, string Project), RoslynProjectCompilation> _baselineCompilations = new();
    private readonly Dictionary<string, Dictionary<string, string>> _renamedProjects = new(StringComparer.Ordinal);
    private readonly HashSet<(string BaseRef, string Project)> _restoredBaselineProjects = [];
    private WorkingTreeSnapshot? _workingTreeSnapshot;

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

    public ProjectEvaluation EvaluateCurrentInIsolatedCopy(string project)
    {
        var key = Program.NormalizePath(project);
        if (!_isolatedCurrentEvaluations.TryGetValue(key, out var evaluation))
        {
            _workingTreeSnapshot ??= WorkingTreeSnapshot.Create(RepoRoot);
            var projectPath = Path.Combine(
                _workingTreeSnapshot.Root,
                key.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(projectPath))
            {
                MsBuildProjectEvaluator.Restore(_workingTreeSnapshot.Root, key);
            }

            evaluation = MsBuildProjectEvaluator.Evaluate(_workingTreeSnapshot.Root, key);
            _isolatedCurrentEvaluations[key] = evaluation;
        }

        return evaluation;
    }

    public ProjectEvaluation EvaluateBaseline(string baseRef, string project) =>
        EvaluateBaseline(baseRef, project, baselineFiles: null);

    public ProjectEvaluation EvaluateBaseline(
        string baseRef,
        string project,
        IReadOnlyCollection<string>? baselineFiles)
    {
        var normalizedProject = Program.NormalizePath(project);
        var snapshot = GetSnapshot(baseRef);
        var baselineProject = ResolveBaselineProject(baseRef, snapshot, normalizedProject);
        if (baselineProject is null && baselineFiles is { Count: > 0 })
        {
            foreach (var baselineFile in baselineFiles)
            {
                baselineProject = ResolveBaselineProjectForFile(
                    baseRef,
                    snapshot,
                    Program.NormalizePath(baselineFile));
                if (baselineProject is not null) break;
            }
        }

        return GetOrEvaluateResolvedBaseline(baseRef, snapshot, baselineProject, normalizedProject);
    }

    public string GetBaselineRoot(string baseRef) => GetSnapshot(baseRef).Root;

    public string GetCurrentRoot(string project)
    {
        var key = Program.NormalizePath(project);
        return _isolatedCurrentEvaluations.ContainsKey(key) && _workingTreeSnapshot is not null
            ? _workingTreeSnapshot.Root
            : RepoRoot;
    }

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

    public RoslynProjectCompilation GetBaselineCompilation(string baseRef, string project) =>
        GetBaselineCompilation(baseRef, project, baselineFile: null);

    public RoslynProjectCompilation GetBaselineCompilation(
        string baseRef,
        string project,
        string? baselineFile)
    {
        var normalizedProject = Program.NormalizePath(project);
        var snapshot = GetSnapshot(baseRef);
        var baselineProject = baselineFile is not null
            ? ResolveBaselineProjectForFile(
                  baseRef,
                  snapshot,
                  Program.NormalizePath(baselineFile))
              ?? ResolveBaselineProject(baseRef, snapshot, normalizedProject)
            : ResolveBaselineProject(baseRef, snapshot, normalizedProject);

        var keyProject = baselineProject ?? normalizedProject;
        var key = (baseRef, keyProject);
        if (!_baselineCompilations.TryGetValue(key, out var compilation))
        {
            compilation = RoslynProjectCompilation.Create(
                GetBaselineRoot(baseRef),
                GetOrEvaluateResolvedBaseline(baseRef, snapshot, baselineProject, normalizedProject));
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
        _workingTreeSnapshot?.Dispose();
        _workingTreeSnapshot = null;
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

    private ProjectEvaluation GetOrEvaluateResolvedBaseline(
        string baseRef,
        BaselineSnapshot snapshot,
        string? baselineProject,
        string fallbackKeyProject)
    {
        var key = (baseRef, baselineProject ?? fallbackKeyProject);
        if (_baselineEvaluations.TryGetValue(key, out var evaluation)) return evaluation;

        if (baselineProject is null)
        {
            evaluation = ProjectEvaluation.Empty;
        }
        else
        {
            if (_restoredBaselineProjects.Add((baseRef, baselineProject)))
            {
                MsBuildProjectEvaluator.Restore(snapshot.Root, baselineProject);
            }

            evaluation = MsBuildProjectEvaluator.Evaluate(snapshot.Root, baselineProject);
        }

        _baselineEvaluations[key] = evaluation;
        return evaluation;
    }

    private string? ResolveBaselineProject(
        string baseRef,
        BaselineSnapshot snapshot,
        string project)
    {
        if (!_renamedProjects.TryGetValue(baseRef, out var renames))
        {
            renames = Program.RenamedFileSources(RepoRoot, baseRef, "*.csproj")
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
            _renamedProjects[baseRef] = renames;
        }

        if (renames.TryGetValue(project, out var originalPath)
            && File.Exists(Path.Combine(snapshot.Root, originalPath.Replace('/', Path.DirectorySeparatorChar))))
        {
            return originalPath;
        }

        return File.Exists(Path.Combine(snapshot.Root, project.Replace('/', Path.DirectorySeparatorChar)))
            ? project
            : null;
    }

    private string? ResolveBaselineProjectForFile(
        string baseRef,
        BaselineSnapshot snapshot,
        string baselineFile)
    {
        var snapshotPath = Path.Combine(
            snapshot.Root,
            baselineFile.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(snapshotPath)) return null;

        var directory = Path.GetDirectoryName(baselineFile);
        while (true)
        {
            var fullDirectory = string.IsNullOrEmpty(directory)
                ? snapshot.Root
                : Path.Combine(snapshot.Root, directory.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(fullDirectory))
            {
                var candidates = Directory.GetFiles(fullDirectory, "*.csproj")
                    .Select(candidate => Program.NormalizePath(Path.GetRelativePath(snapshot.Root, candidate)))
                    .Order(StringComparer.Ordinal);
                foreach (var candidate in candidates)
                {
                    var evaluation = GetOrEvaluateResolvedBaseline(
                        baseRef,
                        snapshot,
                        candidate,
                        candidate);
                    if (evaluation.CompileItems.Contains(baselineFile, StringComparer.Ordinal))
                    {
                        return candidate;
                    }
                }
            }

            if (string.IsNullOrEmpty(directory)) return null;
            directory = Path.GetDirectoryName(directory);
        }
    }
}
