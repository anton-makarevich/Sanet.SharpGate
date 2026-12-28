// SharpGate: diff-scoped .NET analyzer and style gate.
//
// Runs two diff-scoped `dotnet format` passes plus source rules over only the C# files changed
// against a base ref (default: origin/main), and fails when any finding remains after applying the
// configured allowlist:
//
//   dotnet format analyzers ...  analyzer rules opted in by the repository's root .editorconfig
//   dotnet format style ...      code-style rules opted in by the repository's root .editorconfig
//   AG0001                       custom source rule: record members using arrays/collection
//                                types with reference equality (Rider's suspicious-equality
//                                inspection, which dotnet format cannot report)
//
// Project prefixes, the allowlist path, and the code-metrics validation project come from
// tools/analyzer-gate/config.json (override with `--config <path>`). Rule IDs are derived from the
// root .editorconfig so the gate cannot drift from the analyzer configuration.
// IDE0005 is not reported on build without GenerateDocumentationFile, so the style formatter is the
// deterministic way to enforce it. Both passes report into the same Finding path and share the
// allowlist.
//
// The allowlist is deliberately tiny: it exists only for findings that cannot be fixed without
// changing a public contract that this repository's tests or views pin. Each entry is
// `path:RULE[:symbol]`: the optional symbol limits the entry to the declaration the analyzer
// names in the message, so an entry cannot blanket a whole file. An entry that matches no finding
// fails the gate when its file is part of the diff so the list cannot rot.
//
// The gate also rejects suppressions introduced by the diff: a changed file may keep the
// `#pragma warning disable` or [SuppressMessage] it already carried on the base ref, but it must
// not add one for a gated rule. Otherwise "zero tolerance" would only mean "tolerate everything
// the compiler was told to ignore".
//
// Usage:
//   sharpgate [--config <path>] [files...]
//
// Environment:
//   ANALYZER_BASE              git ref to diff against (default: origin/main)
//   ANALYZER_GATE_KEEP_REPORT  set to 1 to keep the report directories

using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Sanet.SharpGate;

internal static class Program
{
    private const string DefaultBase = "origin/main";
    private const string SuspiciousRecordEqualityRule = EditorConfigRuleSet.SuspiciousRecordEqualityRule;

    private static int Main(string[] args)
    {
        if (!TryCaptureGit(null, ["rev-parse", "--show-toplevel"], out var repoRootOutput))
        {
            return Fail("not inside a git repository");
        }

        var repoRoot = repoRootOutput.Trim();
        if (repoRoot.Length == 0)
        {
            return Fail("git could not report the repository root");
        }

        if (!TryParseArguments(args, out var configPath, out var fileArguments, out var argumentError))
        {
            return Fail(argumentError!);
        }

        if (!AnalyzerGateConfiguration.TryLoad(repoRoot, configPath, out var configuration, out var configError))
        {
            return Fail(configError!);
        }

        if (!EditorConfigRuleSet.TryLoad(repoRoot, out var rules, out var rulesError))
        {
            return Fail(rulesError!);
        }

        var baseRef = ResolveBase(repoRoot);
        if (baseRef is null)
        {
            return 1;
        }

        var baseCommit = ResolveBaseCommit(repoRoot, baseRef);
        if (baseCommit is null)
        {
            return 1;
        }

        Console.WriteLine($"Analyzer gate: diff against {baseRef}");

        var status = 0;
        var explicitFiles = new List<string>();
        var configChanged = false;
        var codeMetricsConfigPath = configuration!.CodeMetricsConfigPath;
        foreach (var arg in fileArguments)
        {
            var path = CanonicalizePath(repoRoot, arg);
            if (path == codeMetricsConfigPath)
            {
                configChanged = true;
            }
            else
            {
                explicitFiles.Add(path);
            }
        }

        var explicitMode = explicitFiles.Count > 0;
        List<string> changedFiles;
        List<string> deletedSourceFiles;
        if (explicitMode)
        {
            changedFiles = explicitFiles;
            deletedSourceFiles = [];
        }
        else
        {
            var configFiles = ChangedFiles(repoRoot, baseCommit, codeMetricsConfigPath);
            if (configFiles is null) return 1;
            configChanged |= configFiles.Count > 0;

            var sourceFiles = ChangedFiles(repoRoot, baseCommit, "*.cs");
            if (sourceFiles is null) return 1;
            changedFiles = sourceFiles;

            var deletedFiles = DeletedFiles(repoRoot, baseCommit, "*.cs");
            if (deletedFiles is null) return 1;
            deletedSourceFiles = deletedFiles;
        }

        if (configChanged)
        {
            if (!configuration.TryValidateCodeMetricsProject(repoRoot, out var validationError))
            {
                return Fail(validationError!);
            }

            Console.WriteLine($"{codeMetricsConfigPath} changed; validating CA1509...");
            var build = Run(
                "dotnet",
                ["build", configuration.CodeMetricsConfigValidationProject, "-warnaserror:CA1509", "-v:q"],
                repoRoot);
            if (build.ExitCode != 0)
            {
                Console.Error.WriteLine($"{build.StandardOutput}{build.StandardError}");
                status = 1;
            }
        }

        if (changedFiles.Count == 0 && deletedSourceFiles.Count == 0)
        {
            Console.WriteLine($"No changed C# files to analyze (base: {baseRef}).");
            return status;
        }

        var projects = GroupByProject(repoRoot, changedFiles, configuration);
        if (projects is null)
        {
            return 1;
        }

        var deletedFilesByProject = GroupDeletedFilesByProject(repoRoot, deletedSourceFiles, configuration);
        if (projects.Count == 0 && deletedFilesByProject.Count == 0)
        {
            Console.WriteLine("No C# files to analyze.");
            return status;
        }

        var renamedSources = RenamedFileSources(repoRoot, baseCommit, "*.cs");
        if (renamedSources is null)
        {
            return 1;
        }

        var exclusions = ReadExclusions(repoRoot, configuration);
        var excluded = new List<Finding>();
        var failures = new List<Finding>();

        if (!RestoreProjects(repoRoot, projects, out var restoreError))
        {
            return Fail(restoreError);
        }

        using var analysisContext = new AnalysisContext(repoRoot);

        List<string> suppressionFailures;
        try
        {
            suppressionFailures = FindNewSuppressions(
                repoRoot, baseCommit, projects, configuration, rules!, renamedSources, analysisContext);
        }
        catch (ProjectEvaluationException exception)
        {
            return Fail(exception.Message);
        }

        foreach (var failure in suppressionFailures)
        {
            Console.Error.WriteLine($"ERROR: {failure}");
        }

        if (suppressionFailures.Count > 0) status = 1;

        var workDirectory = CreateWorkDirectory();
        if (workDirectory is null)
        {
            return 1;
        }

        try
        {
            var index = 0;
            foreach (var (project, files) in projects)
            {
                index++;
                Console.WriteLine($"Analyzing changed file(s) in {project}:");
                foreach (var file in files)
                {
                    Console.WriteLine($"  {file}");
                }

                if (!AnalyzeProject(
                        repoRoot, project, files,
                        Path.Combine(workDirectory, $"report-{index}"),
                        runAnalyzers: !configuration.IsStyleOnlyProject(project),
                        out var findings))
                {
                    return 1;
                }

                foreach (var finding in findings)
                {
                    if (exclusions.IsExcluded(finding))
                    {
                        excluded.Add(finding);
                    }
                    else
                    {
                        failures.Add(finding);
                    }
                }
            }

            List<Finding> recordFindings;
            try
            {
                recordFindings = FindSuspiciousRecordEqualityFindings(
                    repoRoot, baseCommit, projects, deletedFilesByProject, analysisContext);
            }
            catch (ProjectEvaluationException exception)
            {
                return Fail(exception.Message);
            }

            foreach (var finding in recordFindings)
            {
                if (exclusions.IsExcluded(finding))
                {
                    excluded.Add(finding);
                }
                else
                {
                    failures.Add(finding);
                }
            }
        }
        finally
        {
            Cleanup(workDirectory);
        }

        if (excluded.Count > 0)
        {
            Console.WriteLine($"Excluded by {configuration.ExclusionsFile} ({excluded.Count}):");
            foreach (var finding in excluded)
            {
                Console.WriteLine($"  {finding.File}({finding.Line}): {finding.Rule} {finding.Message}");
            }
        }

        if (!explicitMode && projects.Count > 0)
        {
            var analyzedFiles = projects.Values
                .SelectMany(files => files)
                .ToHashSet(StringComparer.Ordinal);
            var unused = exclusions.Unmatched(analyzedFiles).ToList();
            if (unused.Count > 0)
            {
                Console.Error.WriteLine($"ERROR: {configuration.ExclusionsFile} has entries that matched no finding:");
                foreach (var entry in unused)
                {
                    Console.Error.WriteLine($"  {entry}");
                }
                status = 1;
            }
        }

        if (failures.Count == 0)
        {
            Console.WriteLine("No analyzer findings outside the allowlist.");
            return status;
        }

        Console.WriteLine($"Analyzer findings outside the allowlist ({failures.Count}):");
        foreach (var finding in failures)
        {
            Console.WriteLine($"  {finding.File}({finding.Line}): {finding.Rule} {finding.Message}");
        }

        return 1;
    }

    internal static bool TryParseArguments(
        string[] args,
        out string? configPath,
        out List<string> files,
        out string? error)
    {
        configPath = null;
        files = [];
        error = null;
        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            if (argument == "--")
            {
                for (var fileIndex = index + 1; fileIndex < args.Length; fileIndex++)
                {
                    files.Add(args[fileIndex]);
                }

                break;
            }

            if (argument == "--config")
            {
                if (configPath is not null)
                {
                    error = "--config may be specified only once";
                    return false;
                }
                if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
                {
                    error = "--config requires a path";
                    return false;
                }
                configPath = args[++index];
            }
            else if (argument.StartsWith("--config=", StringComparison.Ordinal))
            {
                if (configPath is not null)
                {
                    error = "--config may be specified only once";
                    return false;
                }
                var value = argument["--config=".Length..];
                if (string.IsNullOrWhiteSpace(value))
                {
                    error = "--config requires a path";
                    return false;
                }
                configPath = value;
            }
            else
            {
                files.Add(argument);
            }
        }

        return true;
    }

    internal static string? ResolveBase(string repoRoot)
    {
        var requested = Environment.GetEnvironmentVariable("ANALYZER_BASE");
        var explicitBase = !string.IsNullOrWhiteSpace(requested);
        var baseRef = explicitBase ? requested! : DefaultBase;

        if (GitRefExists(repoRoot, baseRef))
        {
            return baseRef;
        }

        if (explicitBase)
        {
            Fail($"Base '{baseRef}' not found. Run 'git fetch' or set ANALYZER_BASE to an existing ref.");
            return null;
        }

        Console.Error.WriteLine($"Base '{baseRef}' not found, falling back to 'main'. Run 'git fetch' for an up-to-date diff.");
        baseRef = "main";
        if (GitRefExists(repoRoot, baseRef))
        {
            return baseRef;
        }

        Fail("neither the requested base nor 'main' exists. Run 'git fetch' or set ANALYZER_BASE.");
        return null;
    }

    /// <summary>
    /// Resolves the comparison commit once so file selection and every baseline read use the same
    /// immutable revision, even when the configured ref is symbolic and moves during the run.
    /// </summary>
    internal static string? ResolveBaseCommit(string repoRoot, string baseRef)
    {
        var result = Run("git", ["merge-base", baseRef, "HEAD"], repoRoot);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            Fail(
                $"could not determine the merge base between '{baseRef}' and HEAD. "
                + "Run 'git fetch' or set ANALYZER_BASE to a ref with common history.");
            return null;
        }

        return result.StandardOutput.Trim();
    }

    private static bool GitRefExists(string repoRoot, string reference) =>
        Run("git", ["rev-parse", "--verify", "--quiet", reference], repoRoot).ExitCode == 0;

    internal static List<string>? ChangedFiles(string repoRoot, string baseRef, string pathSpec)
    {
        var output = new List<string>();
        if (!TryCaptureGit(repoRoot, ["diff", "--name-only", "-z", "--diff-filter=ACMR", $"{baseRef}...HEAD", "--", pathSpec], out var committed)
            || !TryCaptureGit(repoRoot, ["diff", "--name-only", "-z", "--diff-filter=ACMR", "HEAD", "--", pathSpec], out var uncommitted)
            || !TryCaptureGit(repoRoot, ["ls-files", "-z", "--others", "--exclude-standard", "--", pathSpec], out var untracked))
        {
            return null;
        }

        output.AddRange(NullSeparated(committed));
        output.AddRange(NullSeparated(uncommitted));
        output.AddRange(NullSeparated(untracked));
        return output.Select(NormalizePath).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    internal static List<string>? DeletedFiles(string repoRoot, string baseRef, string pathSpec)
    {
        var output = new List<string>();
        if (!TryCaptureGit(repoRoot, ["diff", "--name-only", "-z", "--diff-filter=D", $"{baseRef}...HEAD", "--", pathSpec], out var committed)
            || !TryCaptureGit(repoRoot, ["diff", "--name-only", "-z", "--diff-filter=D", "HEAD", "--", pathSpec], out var uncommitted)
            || !TryCaptureGit(repoRoot, ["diff", "--name-status", "-z", "--diff-filter=R", $"{baseRef}...HEAD", "--", pathSpec], out var committedRenames)
            || !TryCaptureGit(repoRoot, ["diff", "--name-status", "-z", "--diff-filter=R", "HEAD", "--", pathSpec], out var uncommittedRenames))
        {
            return null;
        }

        output.AddRange(NullSeparated(committed));
        output.AddRange(NullSeparated(uncommitted));
        output.AddRange(RenamedFromPaths(committedRenames));
        output.AddRange(RenamedFromPaths(uncommittedRenames));
        return output
            .Select(NormalizePath)
            .Where(file => !File.Exists(Path.Combine(repoRoot, file)))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static IEnumerable<string> RenamedFromPaths(string text)
    {
        var tokens = NullSeparated(text).ToList();
        for (var index = 0; index + 2 < tokens.Count; index += 3)
        {
            if (tokens[index].StartsWith('R')) yield return tokens[index + 1];
        }
    }

    internal static Dictionary<string, string>? RenamedFileSources(
        string repoRoot,
        string baseRef,
        string pathSpec)
    {
        if (!TryCaptureGit(
                repoRoot,
                ["diff", "--name-status", "-z", "--diff-filter=R", $"{baseRef}...HEAD", "--", pathSpec],
                out var committed)
            || !TryCaptureGit(
                repoRoot,
                ["diff", "--name-status", "-z", "--diff-filter=R", "HEAD", "--", pathSpec],
                out var uncommitted))
        {
            return null;
        }

        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        AddRenames(committed, mapping);
        AddRenames(uncommitted, mapping);
        return mapping;
    }

    private static void AddRenames(string text, Dictionary<string, string> mapping)
    {
        var tokens = NullSeparated(text).ToList();
        for (var index = 0; index + 2 < tokens.Count; index += 3)
        {
            if (!tokens[index].StartsWith('R')) continue;

            var oldPath = NormalizePath(tokens[index + 1]);
            var newPath = NormalizePath(tokens[index + 2]);
            var sourcePath = oldPath;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (mapping.TryGetValue(sourcePath, out var previous) && visited.Add(sourcePath))
            {
                sourcePath = previous;
            }

            mapping[newPath] = sourcePath;
        }
    }

    internal static List<string> FindNewSuppressions(
        string repoRoot,
        string baseRef,
        SortedDictionary<string, List<string>> projects,
        AnalyzerGateConfiguration configuration,
        EditorConfigRuleSet rules,
        IReadOnlyDictionary<string, string> renamedSources)
    {
        using var context = new AnalysisContext(repoRoot);
        return FindNewSuppressions(repoRoot, baseRef, projects, configuration, rules, renamedSources, context);
    }

    internal static List<string> FindNewSuppressions(
        string repoRoot,
        string baseRef,
        SortedDictionary<string, List<string>> projects,
        AnalyzerGateConfiguration configuration,
        EditorConfigRuleSet rules,
        IReadOnlyDictionary<string, string> renamedSources,
        AnalysisContext context) =>
        SuppressionScanner.FindNewSuppressions(
            repoRoot, baseRef, projects, configuration, rules, renamedSources, context);

    internal static List<string> FindProjectGlobalAliases(string repoRoot, string projectFile)
    {
        using var context = new AnalysisContext(repoRoot);
        return SuppressionScanner.FindProjectGlobalAliases(repoRoot, projectFile, context);
    }

    internal static List<string> FindBaselineProjectGlobalAliases(
        string repoRoot,
        string baseRef,
        string projectFile)
    {
        using var context = new AnalysisContext(repoRoot);
        return SuppressionScanner.FindBaselineProjectGlobalAliases(repoRoot, baseRef, projectFile, context);
    }

    internal static List<string> FindNewSuppressionsIn(
        string file,
        string? baselineSource,
        string currentSource,
        IReadOnlyCollection<string> gatedRules,
        IReadOnlyCollection<string>? projectAliases = null,
        IReadOnlyCollection<string>? baselineProjectAliases = null) =>
        SuppressionScanner.FindNewSuppressionsIn(
            file,
            baselineSource,
            currentSource,
            gatedRules,
            projectAliases,
            baselineProjectAliases);

    internal static SortedDictionary<(string Rule, string Scope), int> SuppressionScopes(
        string? source,
        IReadOnlyCollection<string> gatedRules) =>
        SuppressionScanner.SuppressionScopes(source, gatedRules);

    internal static string SuspiciousRecordEqualityMessage(string record, string member, string type) =>
        $"Record '{record}' member '{member}' uses type '{type}' with suspicious equality.";

    internal static List<(int Line, string Record, string Member, string Type)> FindSuspiciousRecordMembers(
        string? source) =>
        RecordEqualityAnalyzer.FindSuspiciousRecordMembers(source);

    internal static List<(int FileIndex, int Line, string Record, string Member, string Type)>
        FindSuspiciousRecordMembersInSources(
            IReadOnlyList<string?> sources,
            IReadOnlyList<int>? sourceScopes = null,
            IReadOnlyCollection<string>? predefinedSymbols = null,
            IReadOnlyCollection<string>? globalUsings = null) =>
        RecordEqualityAnalyzer.FindSuspiciousRecordMembersInSources(
            sources,
            sourceScopes,
            predefinedSymbols,
            globalUsings);

    internal static List<(int FileIndex, int Line, string Record, string Member, string Type)>
        FindSuspiciousRecordMembersInChanges(
            IReadOnlyList<string?> headSources,
            IReadOnlyList<int> headScopes,
            IReadOnlyList<string?> baseTouchedSources,
            IReadOnlyList<int> baseTouchedScopes,
            IReadOnlySet<int> analyzedFileIndices,
            IReadOnlyCollection<string>? headPredefinedSymbols = null,
            IReadOnlyCollection<string>? basePredefinedSymbols = null,
            IReadOnlyCollection<string>? headGlobalUsings = null,
            IReadOnlyCollection<string>? baseGlobalUsings = null) =>
        RecordEqualityAnalyzer.FindSuspiciousRecordMembersInChanges(
            headSources,
            headScopes,
            baseTouchedSources,
            baseTouchedScopes,
            analyzedFileIndices,
            headPredefinedSymbols,
            basePredefinedSymbols,
            headGlobalUsings,
            baseGlobalUsings);

    internal static List<Finding> FindSuspiciousRecordEqualityFindings(
        string repoRoot,
        string baseRef,
        SortedDictionary<string, List<string>> projects,
        SortedDictionary<string, List<string>> deletedFiles)
    {
        using var context = new AnalysisContext(repoRoot);
        return FindSuspiciousRecordEqualityFindings(
            repoRoot,
            baseRef,
            projects,
            deletedFiles,
            context);
    }

    private static List<Finding> FindSuspiciousRecordEqualityFindings(
        string repoRoot,
        string baseRef,
        SortedDictionary<string, List<string>> projects,
        SortedDictionary<string, List<string>> deletedFiles,
        AnalysisContext context)
    {
        var analyzedFiles = projects.Values
            .SelectMany(projectFiles => projectFiles)
            .Select(NormalizePath)
            .ToHashSet(StringComparer.Ordinal);
        var touchedProjects = projects.Keys
            .Concat(deletedFiles.Keys)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        var results = new List<Finding>();
        var seen = new HashSet<Finding>();
        foreach (var project in touchedProjects)
        {
            var currentEvaluation = context.EvaluateCurrent(project);
            var baselineEvaluation = context.EvaluateBaseline(baseRef, project);
            var baselineRoot = context.GetBaselineRoot(baseRef);
            IReadOnlyList<string> changedProjectFiles = projects.TryGetValue(project, out var projectFiles)
                ? projectFiles.Select(NormalizePath).ToList()
                : [];

            foreach (var currentTarget in currentEvaluation.Targets)
            {
                var baselineTarget = ProjectEvaluation.MatchBaselineTarget(
                    currentEvaluation,
                    baselineEvaluation,
                    currentTarget);
                var headFiles = new List<string>();
                var headSources = new List<string?>();
                var headCandidates = new HashSet<string>(StringComparer.Ordinal);
                foreach (var file in currentTarget.CompileItems.Concat(changedProjectFiles))
                {
                    if (!headCandidates.Add(file)) continue;
                    headFiles.Add(file);
                    var path = Path.Combine(repoRoot, file.Replace('/', Path.DirectorySeparatorChar));
                    headSources.Add(File.Exists(path) ? File.ReadAllText(path) : null);
                }

                var baseSources = new List<string?>();
                var baseCandidates = new HashSet<string>(StringComparer.Ordinal);
                var baselineFiles = baselineTarget?.CompileItems ?? [];
                foreach (var file in baselineFiles.Concat(changedProjectFiles))
                {
                    if (!baseCandidates.Add(file)) continue;
                    var path = Path.Combine(baselineRoot, file.Replace('/', Path.DirectorySeparatorChar));
                    baseSources.Add(File.Exists(path) ? File.ReadAllText(path) : null);
                }

                var analyzedIndices = headFiles
                    .Select((file, index) => (File: file, Index: index))
                    .Where(item => analyzedFiles.Contains(item.File))
                    .Select(item => item.Index)
                    .ToHashSet();

                var findings = RecordEqualityAnalyzer.FindSuspiciousRecordMembersInChanges(
                    headSources,
                    Enumerable.Repeat(0, headSources.Count).ToList(),
                    baseSources,
                    Enumerable.Repeat(0, baseSources.Count).ToList(),
                    analyzedIndices,
                    currentTarget.DefineConstants,
                    baselineTarget?.DefineConstants ?? new HashSet<string>(StringComparer.Ordinal),
                    RoslynProjectCompilation.GlobalUsingsLines(currentTarget),
                    baselineTarget is null
                        ? null
                        : RoslynProjectCompilation.GlobalUsingsLines(baselineTarget));
                foreach (var finding in findings)
                {
                    var result = new Finding(
                        headFiles[finding.FileIndex],
                        finding.Line,
                        SuspiciousRecordEqualityRule,
                        SuspiciousRecordEqualityMessage(finding.Record, finding.Member, finding.Type));
                    if (seen.Add(result))
                    {
                        results.Add(result);
                    }
                }
            }
        }

        return results;
    }

    internal static string MaskLiteralsAndComments(string source) => Mask(source, maskLiterals: true);

    internal static string MaskComments(string source) => Mask(source, maskLiterals: false);

    private static string Mask(string source, bool maskLiterals)
    {
        var masked = new StringBuilder(source.Length);
        var index = 0;
        while (index < source.Length)
        {
            var current = source[index];
            if (current == '/' && index + 1 < source.Length && source[index + 1] == '/')
            {
                index = MaskLineComment(source, index, masked);
            }
            else if (current == '/' && index + 1 < source.Length && source[index + 1] == '*')
            {
                index = MaskBlockComment(source, index, masked);
            }
            else if (IsLiteralStart(source, index))
            {
                index = MaskLiteral(source, index, masked, maskLiterals);
            }
            else
            {
                masked.Append(current);
                index++;
            }
        }

        return masked.ToString();
    }

    private static bool IsLiteralStart(string source, int index)
    {
        if (source[index] is '"' or '\'') return true;
        if (source[index] is not ('$' or '@')) return false;

        for (var probe = index; probe < source.Length && probe < index + 3; probe++)
        {
            if (source[probe] == '"') return true;
            if (source[probe] is not ('$' or '@')) return false;
        }

        return false;
    }

    private static int MaskLiteral(string source, int start, StringBuilder masked, bool maskContent)
    {
        var index = start;
        var verbatim = false;
        var interpolated = false;
        while (index < source.Length && source[index] is '$' or '@')
        {
            if (source[index] == '@') verbatim = true;
            else interpolated = true;
            masked.Append(maskContent ? ' ' : source[index]);
            index++;
        }

        if (index < source.Length && source[index] == '\'')
        {
            return MaskQuotedRun(source, index, '\'', masked, escapes: true, maskContent, interpolated: false);
        }

        var quoteRun = 0;
        while (index + quoteRun < source.Length && source[index + quoteRun] == '"') quoteRun++;
        if (quoteRun >= 3)
        {
            return MaskRawString(source, index, quoteRun, masked, maskContent);
        }

        return MaskQuotedRun(source, index, '"', masked, escapes: !verbatim, maskContent, interpolated);
    }

    private static int MaskQuotedRun(
        string source,
        int start,
        char quote,
        StringBuilder masked,
        bool escapes,
        bool maskContent,
        bool interpolated)
    {
        masked.Append(quote);
        var index = start + 1;
        while (index < source.Length)
        {
            var current = source[index];
            if (escapes && current == '\\' && index + 1 < source.Length)
            {
                AppendLiteral(masked, source, index, 2, maskContent);
                index += 2;
                continue;
            }

            if (interpolated && current == '{')
            {
                if (index + 1 < source.Length && source[index + 1] == '{')
                {
                    AppendLiteral(masked, source, index, 2, maskContent);
                    index += 2;
                    continue;
                }

                index = MaskInterpolationHole(source, index, masked, maskContent);
                continue;
            }

            if (current == quote)
            {
                if (!escapes && index + 1 < source.Length && source[index + 1] == quote)
                {
                    AppendLiteral(masked, source, index, 2, maskContent);
                    index += 2;
                    continue;
                }

                masked.Append(quote);
                return index + 1;
            }

            AppendLiteral(masked, source, index, 1, maskContent);
            index++;
        }

        return index;
    }

    private static int MaskInterpolationHole(
        string source,
        int start,
        StringBuilder masked,
        bool maskContent)
    {
        masked.Append(maskContent ? ' ' : '{');
        var index = start + 1;
        var depth = 1;
        var parentheses = 0;
        var brackets = 0;
        var format = false;
        while (index < source.Length && depth > 0)
        {
            var current = source[index];

            if (format)
            {
                if (current == '}')
                {
                    depth--;
                }

                AppendLiteral(masked, source, index, 1, maskContent);
                index++;
                continue;
            }

            if (current == '/' && index + 1 < source.Length && source[index + 1] == '/')
            {
                index = MaskLineComment(source, index, masked);
                continue;
            }

            if (current == '/' && index + 1 < source.Length && source[index + 1] == '*')
            {
                index = MaskBlockComment(source, index, masked);
                continue;
            }

            if (IsLiteralStart(source, index))
            {
                index = MaskLiteral(source, index, masked, maskContent);
                continue;
            }

            if (current == '{')
            {
                depth++;
                AppendLiteral(masked, source, index, 1, maskContent);
                index++;
                continue;
            }

            if (current == '}')
            {
                depth--;
                AppendLiteral(masked, source, index, 1, maskContent);
                index++;
                continue;
            }

            if (current == '(')
            {
                parentheses++;
            }
            else if (current == ')' && parentheses > 0)
            {
                parentheses--;
            }
            else if (current == '[')
            {
                brackets++;
            }
            else if (current == ']' && brackets > 0)
            {
                brackets--;
            }

            if (current == ':' && depth == 1 && parentheses == 0 && brackets == 0
                && (index == 0 || source[index - 1] != ':')
                && (index + 1 >= source.Length || source[index + 1] != ':'))
            {
                format = true;
            }

            AppendLiteral(masked, source, index, 1, maskContent);
            index++;
        }

        return index;
    }

    private static int MaskRawString(
        string source,
        int start,
        int quoteRun,
        StringBuilder masked,
        bool maskContent)
    {
        masked.Append(maskContent ? new string(' ', quoteRun) : source[start..(start + quoteRun)]);
        var index = start + quoteRun;
        while (index < source.Length)
        {
            if (source[index] == '"')
            {
                var run = 0;
                while (index + run < source.Length && source[index + run] == '"') run++;
                masked.Append(maskContent ? new string(' ', run) : source[index..(index + run)]);
                index += run;
                if (run >= quoteRun) return index;
                continue;
            }

            AppendLiteral(masked, source, index, 1, maskContent);
            index++;
        }

        return index;
    }

    private static void AppendLiteral(
        StringBuilder masked,
        string source,
        int start,
        int length,
        bool maskContent)
    {
        for (var index = start; index < start + length; index++)
        {
            if (maskContent) AppendMaskedCharacter(masked, source[index]);
            else masked.Append(source[index]);
        }
    }

    private static int MaskLineComment(string source, int start, StringBuilder masked)
    {
        var index = start;
        while (index < source.Length && source[index] is not ('\n' or '\r'))
        {
            masked.Append(' ');
            index++;
        }

        return index;
    }

    private static int MaskBlockComment(string source, int start, StringBuilder masked)
    {
        masked.Append(' ', 2);
        var index = start + 2;
        while (index < source.Length)
        {
            if (source[index] == '*' && index + 1 < source.Length && source[index + 1] == '/')
            {
                masked.Append(' ', 2);
                return index + 2;
            }

            AppendMaskedCharacter(masked, source[index]);
            index++;
        }

        return index;
    }

    private static void AppendMaskedCharacter(StringBuilder masked, char character) =>
        masked.Append(character is '\n' or '\r' ? character : ' ');

    private static SortedDictionary<string, List<string>>? GroupByProject(
        string repoRoot,
        List<string> files,
        AnalyzerGateConfiguration configuration)
    {
        var projects = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (!configuration.IsGatedFile(file))
            {
                if (configuration.IsPlatformHeadFile(file))
                {
                    Console.Error.WriteLine($"Skipping platform head code: {file}");
                }
                else
                {
                    Console.Error.WriteLine($"Skipping non-gated code: {file}");
                }
                continue;
            }

            if (!File.Exists(Path.Combine(repoRoot, file)))
            {
                Console.Error.WriteLine($"Skipping missing file: {file}");
                continue;
            }

            var project = FindProject(repoRoot, file);
            if (project is null)
            {
                Fail($"could not determine a single project for {file}");
                return null;
            }

            if (!projects.TryGetValue(project, out var projectFiles))
            {
                projectFiles = [];
                projects[project] = projectFiles;
            }
            projectFiles.Add(file);
        }

        return projects;
    }

    private static SortedDictionary<string, List<string>> GroupDeletedFilesByProject(
        string repoRoot,
        List<string> files,
        AnalyzerGateConfiguration configuration)
    {
        var projects = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (!configuration.IsGatedFile(file)) continue;
            if (configuration.IsPlatformHeadFile(file)) continue;

            var project = FindProject(repoRoot, file);
            if (project is null) continue;

            if (!projects.TryGetValue(project, out var projectFiles))
            {
                projectFiles = [];
                projects[project] = projectFiles;
            }
            projectFiles.Add(file);
        }

        return projects;
    }

    internal static string? FindProject(string repoRoot, string file)
    {
        var directory = Path.GetDirectoryName(file);
        while (true)
        {
            var fullDirectory = string.IsNullOrEmpty(directory)
                ? repoRoot
                : Path.Combine(repoRoot, directory);
            var candidates = Directory.Exists(fullDirectory)
                ? Directory.GetFiles(fullDirectory, "*.csproj")
                : [];
            if (candidates.Length == 1)
            {
                return NormalizePath(Path.GetRelativePath(repoRoot, candidates[0]));
            }
            if (candidates.Length > 1)
            {
                return null;
            }

            if (string.IsNullOrEmpty(directory))
            {
                return null;
            }

            directory = Path.GetDirectoryName(directory);
        }
    }

    private static string? CreateWorkDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sharpgate-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(path);
            return path;
        }
        catch (Exception exception)
        {
            Fail($"could not create a temporary directory: {exception.Message}");
            return null;
        }
    }

    private static bool RestoreProjects(
        string repoRoot,
        SortedDictionary<string, List<string>> projects,
        out string error)
    {
        error = string.Empty;
        var projectFiles = projects.Keys
            .Distinct(StringComparer.Ordinal)
            .Where(project => File.Exists(Path.Combine(repoRoot, project)))
            .Order(StringComparer.Ordinal);
        foreach (var project in projectFiles)
        {
            var result = Run(
                "dotnet",
                ["restore", project, "--verbosity", "quiet"],
                repoRoot);
            if (result.ExitCode != 0)
            {
                Console.Error.WriteLine($"{result.StandardOutput}{result.StandardError}");
                error = $"restore failed for {project}";
                return false;
            }
        }

        return true;
    }

    private static bool AnalyzeProject(
        string repoRoot,
        string project,
        List<string> files,
        string reportDirectory,
        bool runAnalyzers,
        out List<Finding> findings)
    {
        findings = [];
        if (runAnalyzers
            && !RunFormatPass(
                repoRoot, project, files, "analyzers",
                Path.Combine(reportDirectory, "analyzers"), noRestore: false, out findings))
        {
            return false;
        }

        if (!RunFormatPass(
                repoRoot, project, files, "style",
                Path.Combine(reportDirectory, "style"), noRestore: runAnalyzers, out var styleFindings))
        {
            return false;
        }

        findings.AddRange(styleFindings);
        findings = [.. findings.Distinct()];
        return true;
    }

    private static bool RunFormatPass(
        string repoRoot,
        string project,
        List<string> files,
        string subcommand,
        string reportDirectory,
        bool noRestore,
        out List<Finding> findings)
    {
        findings = [];
        Directory.CreateDirectory(reportDirectory);

        List<string> arguments =
        [
            "format", subcommand, project,
            "--verify-no-changes",
            "--severity", "warn",
            "--include"
        ];
        arguments.AddRange(files);
        arguments.AddRange(["--report", reportDirectory, "--verbosity", "quiet"]);
        if (noRestore)
        {
            arguments.Add("--no-restore");
        }

        var log = Path.Combine(reportDirectory, $"{subcommand}.log");
        var result = Run("dotnet", arguments, repoRoot, log);
        if (result.ExitCode != 0 && result.ExitCode != 2)
        {
            Console.Error.WriteLine($"{result.StandardOutput}{result.StandardError}");
            Fail($"{subcommand} run failed for {project}");
            return false;
        }

        var reportPath = Path.Combine(reportDirectory, "format-report.json");
        try
        {
            findings = ReadReport(repoRoot, reportPath);
        }
        catch (Exception exception) when (exception is JsonException
                                          or InvalidOperationException
                                          or KeyNotFoundException
                                          or FormatException
                                          or IOException
                                          or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not read the {subcommand} report '{reportPath}': {exception.Message}");
            Console.Error.WriteLine($"See {log} for the formatter output.");
            Fail($"{subcommand} produced an unreadable report for {project}");
            return false;
        }

        if (result.ExitCode == 2 && findings.Count == 0)
        {
            Console.Error.WriteLine($"{subcommand} reported changes (exit 2) but '{reportPath}' contains no findings.");
            Console.Error.WriteLine($"See {log} for the formatter output.");
            Fail($"{subcommand} reported findings it could not report for {project}");
            return false;
        }

        return true;
    }

    internal static List<Finding> ReadReport(string repoRoot, string reportPath)
    {
        var findings = new List<Finding>();
        if (!File.Exists(reportPath))
        {
            return findings;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(reportPath));
        foreach (var sourceFile in document.RootElement.EnumerateArray())
        {
            var path = Relativize(repoRoot, sourceFile.GetProperty("FilePath").GetString() ?? string.Empty);
            if (!sourceFile.TryGetProperty("FileChanges", out var changes))
            {
                continue;
            }

            foreach (var change in changes.EnumerateArray())
            {
                var rule = change.TryGetProperty("DiagnosticId", out var ruleElement)
                    ? ruleElement.GetString() ?? string.Empty
                    : string.Empty;
                var message = change.TryGetProperty("FormatDescription", out var messageElement)
                    ? messageElement.GetString() ?? string.Empty
                    : string.Empty;
                var prefix = $"warning {rule}: ";
                if (message.StartsWith(prefix, StringComparison.Ordinal))
                {
                    message = message[prefix.Length..];
                }

                findings.Add(new Finding(
                    path,
                    change.TryGetProperty("LineNumber", out var line) ? line.GetInt32() : 0,
                    rule,
                    message));
            }
        }
        return findings;
    }

    internal static Exclusions ReadExclusions(string repoRoot, AnalyzerGateConfiguration configuration)
    {
        var entries = new List<AllowlistEntry>();
        var path = Path.Combine(repoRoot, configuration.ExclusionsFile);
        if (!File.Exists(path))
        {
            return new Exclusions(entries);
        }

        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var columns = line.Split(':', 3);
            if (columns.Length < 2 || columns[0].Length == 0 || columns[1].Length == 0)
            {
                Console.Error.WriteLine(
                    $"WARNING: ignoring invalid exclusion line '{line}' in {configuration.ExclusionsFile}");
                continue;
            }

            var symbol = columns.Length == 3 && columns[2].Trim().Length > 0 ? columns[2].Trim() : null;
            entries.Add(new AllowlistEntry(NormalizePath(columns[0].Trim()), columns[1].Trim(), symbol));
        }

        return new Exclusions(entries);
    }

    internal static string Relativize(string repoRoot, string path)
    {
        var normalized = NormalizePath(path);
        if (Path.IsPathRooted(path))
        {
            var fullPath = Path.GetFullPath(path);
            var root = Path.GetFullPath(repoRoot);
            var relative = NormalizePath(Path.GetRelativePath(root, fullPath));
            if (!relative.StartsWith("..", StringComparison.Ordinal))
            {
                return relative;
            }
        }

        var normalizedRoot = NormalizePath(Path.GetFullPath(repoRoot)).TrimEnd('/');
        var rootPrefix = normalizedRoot + "/";
        var rootIndex = normalized.IndexOf(rootPrefix, StringComparison.Ordinal);
        if (rootIndex >= 0)
        {
            return normalized[(rootIndex + rootPrefix.Length)..];
        }

        if (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            return normalized[2..];
        }

        return normalized;
    }

    internal static string NormalizePath(string path) =>
        Path.DirectorySeparatorChar == Path.AltDirectorySeparatorChar
            ? path
            : path.Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    internal static string CanonicalizePath(string repoRoot, string path) =>
        NormalizePath(Path.GetRelativePath(repoRoot, Path.GetFullPath(path, repoRoot)));

    private static IEnumerable<string> NullSeparated(string text) =>
        text.Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static bool TryCaptureGit(string? workingDirectory, IReadOnlyList<string> arguments, out string output)
    {
        var result = Run("git", arguments, workingDirectory);
        if (result.ExitCode == 0)
        {
            output = result.StandardOutput;
            return true;
        }

        var error = result.StandardError.Trim();
        Console.Error.WriteLine($"ERROR: git {string.Join(' ', arguments)} failed (exit {result.ExitCode}).");
        if (error.Length > 0) Console.Error.WriteLine(error);
        output = string.Empty;
        return false;
    }

    private static ProcessResult Run(string file, IReadOnlyList<string> arguments, string? workingDirectory, string? logPath = null)
    {
        var startInfo = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory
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
        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();

        if (logPath is not null)
        {
            File.WriteAllText(logPath, stdout + stderr);
        }

        return new ProcessResult(process.ExitCode, stdout, stderr);
    }

    private static void Cleanup(string workDirectory)
    {
        if (Environment.GetEnvironmentVariable("ANALYZER_GATE_KEEP_REPORT") == "1")
        {
            Console.WriteLine($"Reports kept in {workDirectory}");
            return;
        }

        try
        {
            Directory.Delete(workDirectory, recursive: true);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"WARNING: could not remove {workDirectory}: {exception.Message}");
        }
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"ERROR: {message}");
        return 1;
    }

    internal sealed record Finding(string File, int Line, string Rule, string Message);

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

    internal sealed record AllowlistEntry(string File, string Rule, string? Symbol)
    {
        public override string ToString() => Symbol is null ? $"{File}:{Rule}" : $"{File}:{Rule}:{Symbol}";
    }

    internal sealed class Exclusions(IReadOnlyList<AllowlistEntry> entries)
    {
        private readonly HashSet<int> _matched = [];

        public bool IsExcluded(Finding finding)
        {
            for (var index = 0; index < entries.Count; index++)
            {
                var entry = entries[index];
                if (!entry.File.Equals(finding.File, StringComparison.Ordinal)) continue;
                if (!entry.Rule.Equals(finding.Rule, StringComparison.Ordinal)) continue;
                if (entry.Symbol is { } symbol
                    && !finding.Message.Contains($"'{symbol}'", StringComparison.Ordinal))
                {
                    continue;
                }

                _matched.Add(index);
                return true;
            }

            return false;
        }

        public IEnumerable<AllowlistEntry> Unmatched(IReadOnlySet<string> analyzedFiles) =>
            entries.Where((entry, index) =>
                !_matched.Contains(index) && analyzedFiles.Contains(entry.File));
    }
}
