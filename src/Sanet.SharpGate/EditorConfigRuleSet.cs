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
        bool? inCsharpSection = false;
        var sectionHeader = string.Empty;
        var sectionPattern = string.Empty;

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
                    // Section applicability is evaluated lazily: an unrelated section that declares
                    // no gated rules must not stop parsing when it has a costly header.
                    sectionHeader = trimmed;
                    sectionPattern = trimmed[1..close];
                    inCsharpSection = null;
                }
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

            if (inCsharpSection is null)
            {
                if (!TryIsCsharpSection(sectionPattern, out var isCsharp, out var sectionError))
                {
                    error = $"invalid section '{sectionHeader}': {sectionError}";
                    return false;
                }

                inCsharpSection = isCsharp;
            }

            if (!inCsharpSection.Value)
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
        error = null;
        var trimmed = header.Trim();
        if (HasImpossibleCsharpSuffix(trimmed))
        {
            return true;
        }

        if (!TryExpandBraces(trimmed, out var patterns, out error))
        {
            return false;
        }

        isCsharp = patterns.Any(CanMatchCsharpPath);
        return true;
    }

    private static bool HasImpossibleCsharpSuffix(string pattern)
    {
        var literalTailStart = pattern.Length;
        while (literalTailStart > 0
               && pattern[literalTailStart - 1] is not ('*' or '?' or '[' or ']' or '{' or '}' or '\\' or '/'))
        {
            literalTailStart--;
        }

        var literalTail = pattern[literalTailStart..];
        if (literalTail.Length == 0)
        {
            return false;
        }

        var length = Math.Min(literalTail.Length, 3);
        return !literalTail[^length..].Equals(".cs"[^length..], StringComparison.OrdinalIgnoreCase);
    }

    private static bool CanMatchCsharpPath(string pattern)
    {
        if (pattern.Length == 0)
        {
            return false;
        }

        var normalized = pattern.Replace('\\', '/');
        if (normalized.StartsWith("/", StringComparison.Ordinal))
        {
            normalized = normalized[1..];
        }

        var tokens = TokenizeGlob(normalized);
        // Everything before the final ".cs" can be produced by the preceding tokens, so the suffix
        // may start at any token boundary.
        var current = new HashSet<int>(Enumerable.Range(0, tokens.Count + 1));
        foreach (var character in ".cs")
        {
            var next = new HashSet<int>();
            foreach (var state in current)
            {
                if (state < tokens.Count)
                {
                    AddTransitions(tokens[state], state, character, next);
                }
            }

            AddEpsilonTransitions(next, tokens);
            current = next;
        }

        return current.Contains(tokens.Count);
    }

    private static List<GlobToken> TokenizeGlob(string pattern)
    {
        var tokens = new List<GlobToken>();
        for (var index = 0; index < pattern.Length; index++)
        {
            var character = pattern[index];
            if (character == '*')
            {
                if (index + 1 < pattern.Length && pattern[index + 1] == '*')
                {
                    while (index + 1 < pattern.Length && pattern[index + 1] == '*')
                    {
                        index++;
                    }

                    if (index + 1 < pattern.Length && pattern[index + 1] == '/')
                    {
                        index++;
                        tokens.Add(new GlobToken(GlobTokenKind.DoubleStarSlash));
                    }
                    else
                    {
                        tokens.Add(new GlobToken(GlobTokenKind.DoubleStar));
                    }
                }
                else
                {
                    tokens.Add(new GlobToken(GlobTokenKind.Star));
                }
            }
            else if (character == '?')
            {
                tokens.Add(new GlobToken(GlobTokenKind.Question));
            }
            else if (character == '[')
            {
                var close = pattern.IndexOf(']', index + 1);
                if (close < 0)
                {
                    tokens.Add(GlobToken.ForLiteral(character));
                    continue;
                }

                tokens.Add(GlobToken.ForCharacterClass(pattern[(index + 1)..close]));
                index = close;
            }
            else
            {
                tokens.Add(GlobToken.ForLiteral(character));
            }
        }

        return tokens;
    }

    private static void AddTransitions(GlobToken token, int state, char character, HashSet<int> next)
    {
        switch (token.Kind)
        {
            case GlobTokenKind.Star when character != '/':
            case GlobTokenKind.DoubleStar:
                next.Add(state);
                break;
            case GlobTokenKind.DoubleStarSlash:
                next.Add(state);
                if (character == '/')
                {
                    next.Add(state + 1);
                }

                break;
            case GlobTokenKind.Question when character != '/':
            case GlobTokenKind.Literal when char.ToUpperInvariant(token.Literal) == char.ToUpperInvariant(character):
            case GlobTokenKind.CharacterClass when MatchesCharacterClass(token.CharacterClass, character):
                next.Add(state + 1);
                break;
        }
    }

    private static void AddEpsilonTransitions(HashSet<int> states, List<GlobToken> tokens)
    {
        var pending = new Stack<int>(states);
        while (pending.Count > 0)
        {
            var state = pending.Pop();
            if (state < tokens.Count
                && tokens[state].Kind is GlobTokenKind.Star or GlobTokenKind.DoubleStar or GlobTokenKind.DoubleStarSlash
                && states.Add(state + 1))
            {
                pending.Push(state + 1);
            }
        }
    }

    private static bool MatchesCharacterClass(string content, char candidate)
    {
        var negated = content.StartsWith('!') || content.StartsWith('^');
        if (negated)
        {
            content = content[1..];
        }

        return MatchesClass(content, candidate) != negated;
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

    private enum GlobTokenKind
    {
        Literal,
        Question,
        Star,
        DoubleStar,
        DoubleStarSlash,
        CharacterClass
    }

    private readonly record struct GlobToken(
        GlobTokenKind Kind,
        char Literal = '\0',
        string CharacterClass = "")
    {
        public static GlobToken ForLiteral(char character) =>
            new(GlobTokenKind.Literal, character);

        public static GlobToken ForCharacterClass(string content) =>
            new(GlobTokenKind.CharacterClass, '\0', content);
    }
}
