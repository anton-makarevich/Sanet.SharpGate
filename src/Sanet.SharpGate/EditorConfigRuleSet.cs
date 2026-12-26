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

    private const int MaxBraceExpansions = 1024;

    private static readonly Regex SeverityEntryPattern = new(
        @"^dotnet_diagnostic\.(?<id>[A-Za-z]+\d+)\.severity$",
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

        if (!TryParse(content, out var parsed, out var parseError))
        {
            error = $"could not parse '.editorconfig' at '{path}': {parseError}";
            return false;
        }

        rules = parsed;
        error = null;
        return true;
    }

    public static EditorConfigRuleSet Parse(string content)
    {
        if (!TryParse(content, out var rules, out var error))
        {
            throw new FormatException(error);
        }

        return rules!;
    }

    internal static bool TryParse(
        string content,
        out EditorConfigRuleSet? rules,
        out string? error)
    {
        rules = null;
        error = null;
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
                    if (!TryIsCsharpSection(trimmed[1..close], out inCsharpSection, out var sectionError))
                    {
                        error = $"invalid section '{trimmed}': {sectionError}";
                        return false;
                    }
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
        rules = new EditorConfigRuleSet(
            [.. analyzer],
            [.. style],
            [.. gated],
            [.. styleOnly]);
        return true;
    }

    private static bool TryIsCsharpSection(
        string header,
        out bool isCsharp,
        out string? error)
    {
        isCsharp = false;
        if (!TryExpandBraces(header.Trim(), out var patterns, out error))
        {
            return false;
        }

        isCsharp = patterns.Any(CanMatchCsharpPath);
        return true;
    }

    private static bool CanMatchCsharpPath(string pattern)
    {
        if (pattern.Length == 0)
        {
            return false;
        }

        var candidate = new StringBuilder();
        for (var index = 0; index < pattern.Length; index++)
        {
            var character = pattern[index];
            if (character == '*')
            {
                while (index + 1 < pattern.Length && pattern[index + 1] == '*')
                {
                    index++;
                }

                candidate.Append("x.cs");
            }
            else if (character == '?')
            {
                candidate.Append('s');
            }
            else if (character == '[')
            {
                var close = pattern.IndexOf(']', index + 1);
                if (close < 0)
                {
                    candidate.Append(character);
                    continue;
                }

                candidate.Append(ChooseCharacterInClass(pattern[(index + 1)..close]));
                index = close;
            }
            else
            {
                candidate.Append(character);
            }
        }

        var path = candidate.ToString();
        return path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
               && GlobToRegex(pattern).IsMatch(path);
    }

    private static char ChooseCharacterInClass(string content)
    {
        var negated = content.StartsWith('!') || content.StartsWith('^');
        if (negated)
        {
            content = content[1..];
        }

        foreach (var candidate in "abcdefghijklmnopqrstuvwxyz0123456789_.-")
        {
            if (MatchesClass(content, candidate) != negated)
            {
                return candidate;
            }
        }

        return 's';
    }

    private static bool MatchesClass(string content, char candidate)
    {
        for (var index = 0; index < content.Length; index++)
        {
            var start = content[index];
            if (start == '\\' && index + 1 < content.Length)
            {
                start = content[++index];
            }

            if (index + 2 < content.Length && content[index + 1] == '-')
            {
                var end = content[index + 2];
                if (candidate >= start && candidate <= end)
                {
                    return true;
                }
                index += 2;
                continue;
            }

            if (candidate == start)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryExpandBraces(
        string pattern,
        out List<string> expanded,
        out string? error)
    {
        expanded = [];
        error = null;
        var pending = new Stack<string>();
        pending.Push(pattern);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            var open = current.IndexOf('{');
            if (open < 0)
            {
                expanded.Add(current);
                if (expanded.Count > MaxBraceExpansions)
                {
                    error = $"brace expansion exceeds the limit of {MaxBraceExpansions} patterns";
                    return false;
                }
                continue;
            }

            var depth = 0;
            var close = -1;
            for (var index = open; index < current.Length; index++)
            {
                if (current[index] == '{')
                {
                    depth++;
                }
                else if (current[index] == '}' && --depth == 0)
                {
                    close = index;
                    break;
                }
            }

            if (close < 0)
            {
                expanded.Add(current);
                continue;
            }

            var alternatives = SplitBraceAlternatives(current[(open + 1)..close]);
            if (alternatives.Count == 0)
            {
                expanded.Add(current);
                continue;
            }

            if (expanded.Count + pending.Count + alternatives.Count > MaxBraceExpansions)
            {
                error = $"brace expansion exceeds the limit of {MaxBraceExpansions} patterns";
                return false;
            }

            var prefix = current[..open];
            var suffix = current[(close + 1)..];
            for (var index = alternatives.Count - 1; index >= 0; index--)
            {
                pending.Push(prefix + alternatives[index] + suffix);
            }
        }

        return true;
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
