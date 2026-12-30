namespace Sanet.SharpGate;

internal sealed record SourceLine(int Offset, int Depth, string Text);

internal sealed record ConditionalLine(string Chain, bool IsActive, bool IsCertain);

internal static class ConditionalCompilation
{
    private enum ConditionTruth
    {
        False,
        True,
        Unknown
    }

    private sealed class ConditionalFrame(string chain, ConditionTruth branchTruth)
    {
        public string Chain { get; set; } = chain;

        public ConditionTruth BranchTruth { get; set; } = branchTruth;

        public bool EarlierBranchTrue { get; set; }

        public bool AllPreviousFalse { get; set; } = true;
    }

    public static List<SourceLine> ReadLines(string code)
    {
        var lines = new List<SourceLine>();
        var depth = 0;
        var start = 0;
        for (var position = 0; position <= code.Length; position++)
        {
            var atEnd = position == code.Length;
            if (!atEnd && code[position] is not ('\n' or '\r')) continue;

            var text = code[start..position];
            lines.Add(new SourceLine(start, depth, text));
            foreach (var character in text)
            {
                if (character == '{') depth++;
                else if (character == '}') depth--;
            }

            if (!atEnd && code[position] == '\r' && position + 1 < code.Length && code[position + 1] == '\n')
            {
                position++;
            }

            start = position + 1;
        }

        return lines;
    }

    public static List<ConditionalLine> Analyze(
        IReadOnlyList<SourceLine> lines,
        IReadOnlyCollection<string>? predefinedSymbols = null)
    {
        var states = new List<ConditionalLine>(lines.Count);
        var stack = new List<ConditionalFrame>();
        var symbols = new Dictionary<string, ConditionTruth>(StringComparer.Ordinal);

        if (predefinedSymbols is not null)
        {
            foreach (var line in lines)
            {
                var trimmed = line.Text.Trim();
                if (TryDirective(trimmed, "#if", out var initialExpression)
                    || TryDirective(trimmed, "#elif", out initialExpression))
                {
                    foreach (var token in TokenizeCondition(initialExpression))
                    {
                        if (IsIdentifier(token))
                        {
                            symbols.TryAdd(token, ConditionTruth.False);
                        }
                    }
                }
            }

            foreach (var symbol in predefinedSymbols)
            {
                if (!string.IsNullOrWhiteSpace(symbol))
                {
                    symbols[symbol] = ConditionTruth.True;
                }
            }
        }

        foreach (var line in lines)
        {
            var trimmed = line.Text.Trim();

            if (TryDirective(trimmed, "#if", out var expression))
            {
                var truth = EvaluateCondition(expression, symbols);
                stack.Add(new ConditionalFrame($"if:{Compact(expression)}:{TruthName(truth)}", truth));
            }
            else if (TryDirective(trimmed, "#elif", out expression) && stack.Count > 0)
            {
                var frame = stack[^1];
                frame.EarlierBranchTrue |= frame.BranchTruth == ConditionTruth.True;
                frame.AllPreviousFalse &= frame.BranchTruth == ConditionTruth.False;
                var truth = frame.EarlierBranchTrue
                    ? ConditionTruth.False
                    : EvaluateCondition(expression, symbols);
                frame.BranchTruth = truth;
                frame.Chain += $"/elif:{Compact(expression)}:{TruthName(truth)}";
            }
            else if (TryDirective(trimmed, "#else", out _) && stack.Count > 0)
            {
                var frame = stack[^1];
                frame.EarlierBranchTrue |= frame.BranchTruth == ConditionTruth.True;
                frame.AllPreviousFalse &= frame.BranchTruth == ConditionTruth.False;
                var truth = frame.EarlierBranchTrue
                    ? ConditionTruth.False
                    : frame.AllPreviousFalse ? ConditionTruth.True : ConditionTruth.Unknown;
                frame.BranchTruth = truth;
                frame.Chain += $"/else:{TruthName(truth)}";
            }

            var active = stack.All(frame =>
                !frame.EarlierBranchTrue && frame.BranchTruth != ConditionTruth.False);
            var certain = stack.All(frame =>
                !frame.EarlierBranchTrue
                && frame.AllPreviousFalse
                && frame.BranchTruth == ConditionTruth.True);
            states.Add(new ConditionalLine(string.Join('&', stack.Select(frame => frame.Chain)), active, certain));

            if (TryDirective(trimmed, "#endif", out _))
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }

            if (!active) continue;

            if (TryDirective(trimmed, "#define", out var defined))
            {
                var symbol = FirstWord(defined);
                if (symbol.Length > 0)
                {
                    symbols[symbol] = certain ? ConditionTruth.True : ConditionTruth.Unknown;
                }
            }
            else if (TryDirective(trimmed, "#undef", out var undefined))
            {
                var symbol = FirstWord(undefined);
                if (symbol.Length > 0)
                {
                    symbols[symbol] = certain ? ConditionTruth.False : ConditionTruth.Unknown;
                }
            }
        }

        return states;
    }

    public static ConditionalLine StateAt(
        IReadOnlyList<SourceLine> lines,
        IReadOnlyList<ConditionalLine> states,
        int offset)
    {
        var index = LineIndexAt(lines, offset);
        return index < states.Count ? states[index] : new ConditionalLine(string.Empty, true, true);
    }

    public static int LineIndexAt(IReadOnlyList<SourceLine> lines, int offset)
    {
        var index = 0;
        for (var line = 0; line < lines.Count && lines[line].Offset <= offset; line++)
        {
            index = line;
        }

        return index;
    }

    public static string FlattenMaybeActive(
        string source,
        IReadOnlyList<SourceLine> maskedLines,
        IReadOnlyList<ConditionalLine> states)
    {
        var characters = source.ToCharArray();
        for (var index = 0; index < maskedLines.Count; index++)
        {
            var line = maskedLines[index];
            var directiveLine = line.Text.TrimStart().StartsWith('#');
            if (index < states.Count && states[index].IsActive && !directiveLine)
            {
                continue;
            }

            var end = Math.Min(characters.Length, line.Offset + line.Text.Length);
            for (var position = line.Offset; position < end; position++)
            {
                if (characters[position] is not ('\r' or '\n'))
                {
                    characters[position] = ' ';
                }
            }
        }

        return new string(characters);
    }

    private static bool TryDirective(string trimmed, string directive, out string arguments)
    {
        if (trimmed.StartsWith(directive, StringComparison.Ordinal)
            && (trimmed.Length == directive.Length || char.IsWhiteSpace(trimmed[directive.Length])))
        {
            arguments = trimmed[directive.Length..].Trim();
            return true;
        }

        arguments = string.Empty;
        return false;
    }

    private static string FirstWord(string value)
    {
        var end = 0;
        while (end < value.Length && !char.IsWhiteSpace(value[end])) end++;
        return value[..end];
    }

    private static string TruthName(ConditionTruth truth) => truth switch
    {
        ConditionTruth.True => "true",
        ConditionTruth.False => "false",
        _ => "unknown"
    };

    private static ConditionTruth EvaluateCondition(
        string expression,
        IReadOnlyDictionary<string, ConditionTruth> symbols)
    {
        var tokens = TokenizeCondition(expression);
        var index = 0;
        var truth = ParseOr(tokens, ref index, symbols);
        return truth is not null && index == tokens.Count ? truth.Value : ConditionTruth.Unknown;
    }

    private static ConditionTruth? ParseOr(
        IReadOnlyList<string> tokens,
        ref int index,
        IReadOnlyDictionary<string, ConditionTruth> symbols)
    {
        var left = ParseAnd(tokens, ref index, symbols);
        while (left is not null && Peek(tokens, index) == "||")
        {
            index++;
            var right = ParseAnd(tokens, ref index, symbols);
            if (right is null) return null;
            left = Or(left.Value, right.Value);
        }

        return left;
    }

    private static ConditionTruth? ParseAnd(
        IReadOnlyList<string> tokens,
        ref int index,
        IReadOnlyDictionary<string, ConditionTruth> symbols)
    {
        var left = ParseEquality(tokens, ref index, symbols);
        while (left is not null && Peek(tokens, index) == "&&")
        {
            index++;
            var right = ParseEquality(tokens, ref index, symbols);
            if (right is null) return null;
            left = And(left.Value, right.Value);
        }

        return left;
    }

    private static ConditionTruth? ParseEquality(
        IReadOnlyList<string> tokens,
        ref int index,
        IReadOnlyDictionary<string, ConditionTruth> symbols)
    {
        var left = ParseUnary(tokens, ref index, symbols);
        while (left is not null && Peek(tokens, index) is "==" or "!=")
        {
            var equal = tokens[index] == "==";
            index++;
            var right = ParseUnary(tokens, ref index, symbols);
            if (right is null) return null;
            left = Equality(left.Value, right.Value, equal);
        }

        return left;
    }

    private static ConditionTruth? ParseUnary(
        IReadOnlyList<string> tokens,
        ref int index,
        IReadOnlyDictionary<string, ConditionTruth> symbols)
    {
        if (Peek(tokens, index) != "!") return ParsePrimary(tokens, ref index, symbols);

        index++;
        var inner = ParseUnary(tokens, ref index, symbols);
        return inner is null ? null : Not(inner.Value);
    }

    private static ConditionTruth? ParsePrimary(
        IReadOnlyList<string> tokens,
        ref int index,
        IReadOnlyDictionary<string, ConditionTruth> symbols)
    {
        var token = Peek(tokens, index);
        if (token is null) return null;

        index++;
        if (token == "(")
        {
            var inner = ParseOr(tokens, ref index, symbols);
            if (inner is null || Peek(tokens, index) != ")") return null;
            index++;
            return inner;
        }

        if (token == "true") return ConditionTruth.True;
        if (token == "false") return ConditionTruth.False;
        if (!IsIdentifier(token)) return null;

        return symbols.TryGetValue(token, out var value) ? value : ConditionTruth.Unknown;
    }

    private static string? Peek(IReadOnlyList<string> tokens, int index) =>
        index < tokens.Count ? tokens[index] : null;

    private static bool IsIdentifier(string token) =>
        token.Length > 0
        && (char.IsLetter(token[0]) || token[0] == '_')
        && token.All(character => char.IsLetterOrDigit(character) || character == '_');

    private static ConditionTruth And(ConditionTruth left, ConditionTruth right) =>
        left == ConditionTruth.False || right == ConditionTruth.False
            ? ConditionTruth.False
            : left == ConditionTruth.True && right == ConditionTruth.True
                ? ConditionTruth.True
                : ConditionTruth.Unknown;

    private static ConditionTruth Or(ConditionTruth left, ConditionTruth right) =>
        left == ConditionTruth.True || right == ConditionTruth.True
            ? ConditionTruth.True
            : left == ConditionTruth.False && right == ConditionTruth.False
                ? ConditionTruth.False
                : ConditionTruth.Unknown;

    private static ConditionTruth Not(ConditionTruth value) => value switch
    {
        ConditionTruth.True => ConditionTruth.False,
        ConditionTruth.False => ConditionTruth.True,
        _ => ConditionTruth.Unknown
    };

    private static ConditionTruth Equality(ConditionTruth left, ConditionTruth right, bool equal)
    {
        if (left == ConditionTruth.Unknown || right == ConditionTruth.Unknown) return ConditionTruth.Unknown;
        return left == right == equal ? ConditionTruth.True : ConditionTruth.False;
    }

    private static List<string> TokenizeCondition(string expression)
    {
        var tokens = new List<string>();
        for (var index = 0; index < expression.Length;)
        {
            var current = expression[index];
            if (char.IsWhiteSpace(current))
            {
                index++;
                continue;
            }

            if (current is '(' or ')')
            {
                tokens.Add(current.ToString());
                index++;
                continue;
            }

            if (index + 1 < expression.Length)
            {
                var pair = expression.Substring(index, 2);
                if (pair is "&&" or "||" or "==" or "!=")
                {
                    tokens.Add(pair);
                    index += 2;
                    continue;
                }
            }

            if (current == '!')
            {
                tokens.Add("!");
                index++;
                continue;
            }

            if (char.IsLetterOrDigit(current) || current == '_')
            {
                var start = index;
                while (index < expression.Length
                       && (char.IsLetterOrDigit(expression[index]) || expression[index] == '_'))
                {
                    index++;
                }

                tokens.Add(expression[start..index]);
                continue;
            }

            tokens.Add("\0");
            index++;
        }

        return tokens;
    }

    private static string Compact(string text) =>
        new(text.Where(character => !char.IsWhiteSpace(character)).ToArray());
}
