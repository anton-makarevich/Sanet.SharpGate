using System.Text.Json;

namespace Sanet.SharpGate;

/// <summary>
/// The per-repository configuration at <c>tools/analyzer-gate/config.json</c> (overridable with
/// <c>--config &lt;path&gt;</c>). Everything that differs between repositories lives here so the
/// tool itself contains no repository-specific names or fallback project lists.
/// </summary>
internal sealed class AnalyzerGateConfiguration(
    IReadOnlyList<string> analyzedProjectPrefixes,
    IReadOnlyList<string> styleOnlyProjectPrefixes,
    IReadOnlyList<string> platformHeadPrefixes,
    string codeMetricsConfigPath,
    string codeMetricsConfigValidationProject,
    string exclusionsFile)
{
    public const string DefaultRelativePath = "tools/analyzer-gate/config.json";

    public IReadOnlyList<string> AnalyzedProjectPrefixes { get; } = analyzedProjectPrefixes;

    public IReadOnlyList<string> StyleOnlyProjectPrefixes { get; } = styleOnlyProjectPrefixes;

    public IReadOnlyList<string> PlatformHeadPrefixes { get; } = platformHeadPrefixes;

    public string CodeMetricsConfigPath { get; } = codeMetricsConfigPath;

    public string CodeMetricsConfigValidationProject { get; } = codeMetricsConfigValidationProject;

    public string ExclusionsFile { get; } = exclusionsFile;

    public bool IsAnalyzedFile(string file) => Matches(AnalyzedProjectPrefixes, file);

    public bool IsStyleOnlyFile(string file) => Matches(StyleOnlyProjectPrefixes, file);

    public bool IsGatedFile(string file) =>
        !IsPlatformHeadFile(file) && (IsAnalyzedFile(file) || IsStyleOnlyFile(file));

    public bool IsPlatformHeadFile(string file) => Matches(PlatformHeadPrefixes, file);

    public bool IsStyleOnlyProject(string project) => Matches(StyleOnlyProjectPrefixes, project);

    public bool TryValidateCodeMetricsProject(string repoRoot, out string? error)
    {
        var fullPath = Path.GetFullPath(
            Path.Combine(repoRoot, CodeMetricsConfigValidationProject.Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(fullPath))
        {
            error =
                $"codeMetricsConfigValidationProject '{CodeMetricsConfigValidationProject}' does not exist at '{fullPath}'";
            return false;
        }

        error = null;
        return true;
    }

    public static bool TryLoad(
        string repoRoot,
        string? explicitConfigPath,
        out AnalyzerGateConfiguration? configuration,
        out string? error)
    {
        configuration = null;
        error = null;

        string fullPath;
        if (string.IsNullOrWhiteSpace(explicitConfigPath))
        {
            fullPath = Path.Combine(repoRoot, DefaultRelativePath);
        }
        else
        {
            try
            {
                fullPath = Path.GetFullPath(explicitConfigPath, Environment.CurrentDirectory);
            }
            catch (Exception exception) when (exception is ArgumentException
                                              or NotSupportedException
                                              or PathTooLongException)
            {
                error = $"invalid config path '{explicitConfigPath}': {exception.Message}";
                return false;
            }
        }

        if (!File.Exists(fullPath))
        {
            error = $"configuration file not found: {fullPath}";
            return false;
        }

        string text;
        try
        {
            text = File.ReadAllText(fullPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = $"could not read configuration file '{fullPath}': {exception.Message}";
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(
                text,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
        }
        catch (JsonException exception)
        {
            error = $"configuration file '{fullPath}' is not valid JSON: {exception.Message}";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = $"configuration file '{fullPath}' must contain a JSON object";
                return false;
            }

            if (!TryGetStringArray(root, "analyzedProjectPrefixes", fullPath, out var analyzed, out error)
                || !TryGetStringArray(root, "styleOnlyProjectPrefixes", fullPath, out var styleOnly, out error)
                || !TryGetStringArray(root, "platformHeadPrefixes", fullPath, out var platformHeads, out error)
                || !TryGetRequiredString(root, "codeMetricsConfigPath", fullPath, out var codeMetricsConfigPath, out error)
                || !TryGetRequiredString(
                    root,
                    "codeMetricsConfigValidationProject",
                    fullPath,
                    out var validationProject,
                    out error)
                || !TryGetRequiredString(root, "exclusionsFile", fullPath, out var exclusionsFile, out error))
            {
                return false;
            }

            if (analyzed.Count == 0)
            {
                error = $"configuration file '{fullPath}' must define at least one prefix in 'analyzedProjectPrefixes'";
                return false;
            }

            configuration = new AnalyzerGateConfiguration(
                analyzed.Select(NormalizePrefix).ToList(),
                styleOnly.Select(NormalizePrefix).ToList(),
                platformHeads.Select(NormalizePrefix).ToList(),
                NormalizeRelativePath(codeMetricsConfigPath),
                NormalizeRelativePath(validationProject),
                NormalizeRelativePath(exclusionsFile));
            return true;
        }
    }

    private static bool Matches(IReadOnlyList<string> prefixes, string path)
    {
        var normalized = path.Replace('\\', '/');
        foreach (var prefix in prefixes)
        {
            if (prefix.Length == 0 || normalized.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePrefix(string prefix)
    {
        var normalized = prefix.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        if (normalized is "" or "." or "/")
        {
            return string.Empty;
        }

        return normalized.TrimEnd('/') + "/";
    }

    private static string NormalizeRelativePath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized;
    }

    private static bool TryGetProperty(
        JsonElement root,
        string name,
        string configPath,
        out JsonElement value,
        out string? error)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                error = null;
                return true;
            }
        }

        value = default;
        error = $"configuration file '{configPath}' is missing required property '{name}'";
        return false;
    }

    private static bool TryGetRequiredString(
        JsonElement root,
        string name,
        string configPath,
        out string value,
        out string? error)
    {
        value = string.Empty;
        if (!TryGetProperty(root, name, configPath, out var property, out error))
        {
            return false;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            error = $"configuration file '{configPath}' property '{name}' must be a string";
            return false;
        }

        value = property.GetString()?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            error = $"configuration file '{configPath}' property '{name}' must not be empty";
            return false;
        }

        return true;
    }

    private static bool TryGetStringArray(
        JsonElement root,
        string name,
        string configPath,
        out List<string> values,
        out string? error)
    {
        values = [];
        if (!TryGetProperty(root, name, configPath, out var property, out error))
        {
            return false;
        }

        if (property.ValueKind != JsonValueKind.Array)
        {
            error = $"configuration file '{configPath}' property '{name}' must be an array of strings";
            return false;
        }

        foreach (var element in property.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                error = $"configuration file '{configPath}' property '{name}' must be an array of strings";
                return false;
            }

            var value = element.GetString()?.Trim() ?? string.Empty;
            if (value.Length == 0)
            {
                error = $"configuration file '{configPath}' property '{name}' must not contain empty prefixes";
                return false;
            }

            values.Add(value);
        }

        return true;
    }
}
