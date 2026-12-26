using System.Text.RegularExpressions;

namespace Sanet.SharpGate;

/// <summary>
/// The rules gated by a repository, derived from its root <c>.editorconfig</c>. Every C#-applicable
/// section contributes <c>dotnet_diagnostic.&lt;ID&gt;.severity = warning|error</c> entries; IDE
/// rules are classified as style rules and every other ID as an analyzer rule. The custom
/// <c>AG0001</c> rule is always included independently of <c>.editorconfig</c>.
/// </summary>
internal sealed class EditorConfigRuleSet
{
    public const string SuspiciousRecordEqualityRule = "AG0001";

    private static readonly Regex SeverityEntryPattern = new(
        @"^dotnet_diagnostic\.(?<id>[A-Za-z]+\d+)\.severity$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex CsharpExtensionPattern = new(
        @"(?:\.cs(?![A-Za-z0-9_])|\{[^}]*\bcs\b[^}]*\})",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private EditorConfigRuleSet(
        IReadOnlyList<string> analyzerRules,
        IReadOnlyList<string> styleRules,
        IReadOnlyList<string> gatedRules,
        IReadOnlyList<string> styleOnlyGatedRules)
    {
        AnalyzerRules = analyzerRules;
        StyleRules = styleRules;
        GatedRules = gatedRules;
        StyleOnlyGatedRules = styleOnlyGatedRules;
    }

    public IReadOnlyList<string> AnalyzerRules { get; }

    public IReadOnlyList<string> StyleRules { get; }

    public IReadOnlyList<string> GatedRules { get; }

    public IReadOnlyList<string> StyleOnlyGatedRules { get; }

    public static bool TryLoad(
        string repoRoot,
        out EditorConfigRuleSet? rules,
        out string? error)
    {
        rules = null;
        var path = Path.Combine(repoRoot, ".editorconfig");
        if (!File.Exists(path))
        {
            error = $"'.editorconfig' not found at '{path}'";
            return false;
        }

        string content;
        try
        {
            content = File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = $"could not read '.editorconfig' at '{path}': {exception.Message}";
            return false;
        }

        rules = Parse(content);
        error = null;
        return true;
    }

    public static EditorConfigRuleSet Parse(string content)
    {
        var analyzer = new SortedSet<string>(StringComparer.Ordinal)
        {
            SuspiciousRecordEqualityRule
        };
        var style = new SortedSet<string>(StringComparer.Ordinal);
        var inCsharpSection = false;

        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] is '#' or ';')
            {
                continue;
            }

            if (trimmed[0] == '[')
            {
                var close = trimmed.LastIndexOf(']');
                if (close > 0)
                {
                    inCsharpSection = IsCsharpSection(trimmed[1..close]);
                }
                continue;
            }

            if (!inCsharpSection)
            {
                continue;
            }

            var equals = trimmed.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            var key = trimmed[..equals].Trim();
            var value = trimmed[(equals + 1)..].Trim();
            var match = SeverityEntryPattern.Match(key);
            if (!match.Success)
            {
                continue;
            }

            if (!value.Equals("warning", StringComparison.OrdinalIgnoreCase)
                && !value.Equals("error", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var id = match.Groups["id"].Value.ToUpperInvariant();
            if (id.StartsWith("IDE", StringComparison.Ordinal))
            {
                style.Add(id);
            }
            else
            {
                analyzer.Add(id);
            }
        }

        var styleOnly = new SortedSet<string>(style, StringComparer.Ordinal)
        {
            SuspiciousRecordEqualityRule
        };
        var gated = new SortedSet<string>(analyzer, StringComparer.Ordinal);
        gated.UnionWith(style);
        return new EditorConfigRuleSet(
            [.. analyzer],
            [.. style],
            [.. gated],
            [.. styleOnly]);
    }

    private static bool IsCsharpSection(string header) => CsharpExtensionPattern.IsMatch(header);
}
