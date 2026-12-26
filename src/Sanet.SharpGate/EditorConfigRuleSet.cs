using System.Text;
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

    private static readonly string[] CsharpPathSamples =
    [
        "File.cs",
        "src/File.cs",
        "src/nested/File.cs",
        "tools/nested/File.cs"
    ];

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

    private static bool IsCsharpSection(string header)
    {
        foreach (var pattern in ExpandBraces(header.Trim()))
        {
            if (CanMatchCsharpPath(pattern))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CanMatchCsharpPath(string pattern)
    {
        if (pattern.Length == 0)
        {
            return false;
        }

        var wildcardIndex = pattern.IndexOfAny(['*', '?', '[']);
        if (wildcardIndex < 0)
        {
            return pattern.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
        }

        var regex = GlobToRegex(pattern);
        var literalPrefix = pattern[..wildcardIndex];
        var candidates = new[]
        {
            $"{literalPrefix}File.cs",
            $"{literalPrefix}a/File.cs",
            $"{literalPrefix}a/b/File.cs"
        };
        return candidates.Any(regex.IsMatch) || CsharpPathSamples.Any(regex.IsMatch);
    }

    private static IEnumerable<string> ExpandBraces(string pattern)
    {
        var open = pattern.IndexOf('{');
        if (open < 0)
        {
            yield return pattern;
            yield break;
        }

        var depth = 0;
        var close = -1;
        for (var index = open; index < pattern.Length; index++)
        {
            if (pattern[index] == '{')
            {
                depth++;
            }
            else if (pattern[index] == '}' && --depth == 0)
            {
                close = index;
                break;
            }
        }

        if (close < 0)
        {
            yield return pattern;
            yield break;
        }

        var prefix = pattern[..open];
        var suffix = pattern[(close + 1)..];
        var alternatives = SplitBraceAlternatives(pattern[(open + 1)..close]);
        if (alternatives.Count == 0)
        {
            yield return pattern;
            yield break;
        }

        foreach (var alternative in alternatives)
        {
            foreach (var expanded in ExpandBraces(prefix + alternative + suffix))
            {
                yield return expanded;
            }
        }
    }

    private static List<string> SplitBraceAlternatives(string content)
    {
        var alternatives = new List<string>();
        var depth = 0;
        var start = 0;
        for (var index = 0; index < content.Length; index++)
        {
            switch (content[index])
            {
                case '{':
                    depth++;
                    break;
                case '}':
                    depth--;
                    break;
                case ',' when depth == 0:
                    alternatives.Add(content[start..index]);
                    start = index + 1;
                    break;
            }
        }

        alternatives.Add(content[start..]);
        return alternatives;
    }

    private static Regex GlobToRegex(string pattern)
    {
        var normalized = pattern.Replace('\\', '/');
        var anchored = normalized.StartsWith("/", StringComparison.Ordinal);
        if (anchored)
        {
            normalized = normalized[1..];
        }

        var builder = new StringBuilder("^");
        if (!anchored && !normalized.Contains('/'))
        {
            builder.Append("(?:.*/)?");
        }

        for (var index = 0; index < normalized.Length; index++)
        {
            var character = normalized[index];
            switch (character)
            {
                case '*':
                    if (index + 1 < normalized.Length && normalized[index + 1] == '*')
                    {
                        index++;
                        while (index + 1 < normalized.Length && normalized[index + 1] == '*')
                        {
                            index++;
                        }

                        if (index + 1 < normalized.Length && normalized[index + 1] == '/')
                        {
                            index++;
                            builder.Append("(?:.*/)?");
                        }
                        else
                        {
                            builder.Append(".*");
                        }
                    }
                    else
                    {
                        builder.Append("[^/]*");
                    }

                    break;
                case '?':
                    builder.Append("[^/]");
                    break;
                case '[':
                    var close = normalized.IndexOf(']', index + 1);
                    if (close < 0)
                    {
                        builder.Append(Regex.Escape(character.ToString()));
                        break;
                    }

                    var content = normalized[(index + 1)..close];
                    if (content.StartsWith('!'))
                    {
                        content = "^" + content[1..];
                    }

                    builder.Append('[').Append(content.Replace("\\", "\\\\")).Append(']');
                    index = close;
                    break;
                case '/':
                    builder.Append('/');
                    break;
                default:
                    builder.Append(Regex.Escape(character.ToString()));
                    break;
            }
        }

        builder.Append('$');
        return new Regex(builder.ToString(), RegexOptions.CultureInvariant);
    }
}
