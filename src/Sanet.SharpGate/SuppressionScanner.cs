using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Sanet.SharpGate;

internal sealed class SuppressionScanResult
{
    public SortedDictionary<(string Rule, string Scope), int> Scopes { get; } = new();

    public List<UnresolvableSuppression> Unresolvable { get; } = [];

    public Dictionary<(string Rule, string Scope), int> Lines { get; } = new();

    public void AddScope(string rule, string scope, int? line)
    {
        var key = (rule, scope);
        Scopes[key] = Scopes.TryGetValue(key, out var count) ? count + 1 : 1;
        if (line is { } value)
        {
            Lines.TryAdd(key, value);
        }
    }
}

internal sealed record UnresolvableSuppression(int Line, string Scope, string Kind, string Expression);

internal static class SuppressionScanner
{
    private const string AnySuppression = "*";
    private const string NoDeclaration = "<none>";
    private const string UsingScopePrefix = "using:";

    private static readonly Regex PragmaDirectivePattern = new(
        @"^\s*#\s*pragma\s+warning\s+(?<action>disable|restore)\b(?<rules>.*)$",
        RegexOptions.CultureInvariant);

    private static readonly Regex RuleIdInAttributePattern =
        new(@"^(?<id>[A-Za-z]+\d+)(?::|$)", RegexOptions.CultureInvariant);

    private sealed class PragmaStatement(
        int offset,
        int depth,
        string context,
        bool isCertain,
        bool isDisable,
        IReadOnlyList<string> rules)
    {
        public int Offset { get; } = offset;

        public int Depth { get; } = depth;

        public string Context { get; } = context;

        public bool IsCertain { get; } = isCertain;

        public bool IsDisable { get; } = isDisable;

        public IReadOnlyList<string> Rules { get; } = rules;
    }

    private sealed record DeclarationAnchor(
        int Offset,
        int Depth,
        int Line,
        string Key,
        int NodeSpanStart,
        int NodeSpanEnd,
        bool IsUsing);

    public static SortedDictionary<(string Rule, string Scope), int> SuppressionScopes(
        string? source,
        IReadOnlyCollection<string> gatedRules) =>
        Scan(
                source,
                "Example.cs",
                gatedRules,
                compilation: null,
                tree: null,
                predefinedSymbols: null,
                aliases: null)
            .Scopes;

    public static List<string> FindNewSuppressionsIn(
        string file,
        string? baselineSource,
        string currentSource,
        IReadOnlyCollection<string> gatedRules,
        IReadOnlyCollection<string>? projectAliases = null,
        IReadOnlyCollection<string>? baselineProjectAliases = null)
    {
        var current = Scan(
            currentSource,
            file,
            gatedRules,
            compilation: null,
            tree: null,
            predefinedSymbols: null,
            aliases: projectAliases);
        var baseline = baselineSource is null
            ? null
            : Scan(
                baselineSource,
                file,
                gatedRules,
                compilation: null,
                tree: null,
                predefinedSymbols: null,
                aliases: baselineProjectAliases ?? projectAliases);
        return Compare(file, baseline, current);
    }

    public static List<string> FindNewSuppressions(
        string repoRoot,
        string baseRef,
        SortedDictionary<string, List<string>> projects,
        AnalyzerGateConfiguration configuration,
        EditorConfigRuleSet rules,
        IReadOnlyDictionary<string, string> renamedSources,
        AnalysisContext context)
    {
        var failures = new List<string>();
        foreach (var (project, files) in projects)
        {
            var currentCompilations = context.GetCurrentCompilations(project);
            var baselineCompilations = context.GetBaselineCompilations(baseRef, project);
            var baselineRoot = context.GetBaselineRoot(baseRef);
            var gatedRules = configuration.IsStyleOnlyProject(project)
                ? rules.StyleOnlyGatedRules
                : rules.GatedRules;

            foreach (var file in files)
            {
                var currentPath = Path.Combine(repoRoot, file);
                if (!File.Exists(currentPath)) continue;

                var currentSource = File.ReadAllText(currentPath);
                var baselinePath = renamedSources.TryGetValue(file, out var originalPath)
                    ? originalPath
                    : file;
                var fileFailures = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var currentCompilation in currentCompilations)
                {
                    var currentScan = ScanProjectFile(
                        currentSource,
                        file,
                        gatedRules,
                        currentCompilation);
                    var baselineCompilation = FindBaselineCompilation(
                        currentCompilations,
                        baselineCompilations,
                        currentCompilation);
                    var baselineScan = ScanBaselineFile(
                        baselinePath,
                        baselineRoot,
                        gatedRules,
                        baselineCompilation);
                    foreach (var failure in Compare(file, baselineScan, currentScan))
                    {
                        fileFailures.Add(failure);
                    }
                }

                failures.AddRange(fileFailures);
            }
        }

        return failures;
    }

    public static List<string> FindProjectGlobalAliases(
        string repoRoot,
        string projectFile,
        AnalysisContext context)
    {
        var aliases = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var compilation in context.GetCurrentCompilations(projectFile))
        {
            aliases.UnionWith(FindGlobalAliases(compilation));
        }

        return [.. aliases];
    }

    public static List<string> FindBaselineProjectGlobalAliases(
        string repoRoot,
        string baseRef,
        string projectFile,
        AnalysisContext context)
    {
        var aliases = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var compilation in context.GetBaselineCompilations(baseRef, projectFile))
        {
            aliases.UnionWith(FindGlobalAliases(compilation));
        }

        return [.. aliases];
    }

    private static SuppressionScanResult ScanProjectFile(
        string source,
        string file,
        IReadOnlyCollection<string> gatedRules,
        RoslynProjectCompilation projectCompilation)
    {
        if (projectCompilation.Trees.TryGetValue(file, out var tree))
        {
            return Scan(
                tree.GetText().ToString(),
                file,
                gatedRules,
                projectCompilation.Compilation,
                tree,
                projectCompilation.PreprocessorSymbols,
                aliases: null);
        }

        var compilation = projectCompilation.AddExtraFile(file, source, out var extraTree);
        return Scan(
            source,
            file,
            gatedRules,
            compilation,
            extraTree,
            projectCompilation.PreprocessorSymbols,
            aliases: null);
    }

    private static RoslynProjectCompilation? FindBaselineCompilation(
        IReadOnlyList<RoslynProjectCompilation> currentCompilations,
        IReadOnlyList<RoslynProjectCompilation> baselineCompilations,
        RoslynProjectCompilation currentCompilation)
    {
        var match = baselineCompilations.FirstOrDefault(compilation =>
            string.Equals(
                compilation.TargetFramework ?? string.Empty,
                currentCompilation.TargetFramework ?? string.Empty,
                StringComparison.OrdinalIgnoreCase));
        if (match is not null) return match;

        return currentCompilations.Count == 1 && baselineCompilations.Count == 1
            ? baselineCompilations[0]
            : null;
    }

    private static SuppressionScanResult? ScanBaselineFile(
        string baselinePath,
        string baselineRoot,
        IReadOnlyCollection<string> gatedRules,
        RoslynProjectCompilation? baselineCompilation)
    {
        if (baselineCompilation is null) return null;
        if (baselineCompilation.Trees.TryGetValue(baselinePath, out var baselineTree))
        {
            return Scan(
                baselineTree.GetText().ToString(),
                baselinePath,
                gatedRules,
                baselineCompilation.Compilation,
                baselineTree,
                baselineCompilation.PreprocessorSymbols,
                aliases: null);
        }

        var snapshotPath = Path.Combine(
            baselineRoot,
            baselinePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(snapshotPath)) return null;

        var source = File.ReadAllText(snapshotPath);
        var compilation = baselineCompilation.AddExtraFile(baselinePath, source, out var extraTree);
        return Scan(
            source,
            baselinePath,
            gatedRules,
            compilation,
            extraTree,
            baselineCompilation.PreprocessorSymbols,
            aliases: null);
    }

    private static List<string> FindGlobalAliases(RoslynProjectCompilation project)
    {
        var aliases = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (_, tree) in project.Trees)
        {
            var root = tree.GetRoot();
            var model = project.Compilation.GetSemanticModel(tree);
            foreach (var directive in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
            {
                if (directive.Alias is null) continue;
                if (directive.GlobalKeyword.IsKind(SyntaxKind.None)) continue;

                var aliasName = directive.Alias.Name.Identifier.ValueText;
                if (aliasName.Length == 0) continue;

                var targetSymbol = model.GetSymbolInfo(directive.NamespaceOrType).Symbol;
                if (targetSymbol is IAliasSymbol aliasSymbol)
                {
                    targetSymbol = aliasSymbol.Target;
                }

                if (targetSymbol is INamedTypeSymbol named && IsSuppressMessageType(named))
                {
                    aliases.Add(aliasName);
                    continue;
                }

                var normalized = Compact(directive.NamespaceOrType.ToString()).TrimStart('@');
                if (normalized.StartsWith("global::", StringComparison.Ordinal))
                {
                    normalized = normalized["global::".Length..];
                }

                if (string.Equals(
                        normalized,
                        "System.Diagnostics.CodeAnalysis.SuppressMessageAttribute",
                        StringComparison.Ordinal))
                {
                    aliases.Add(aliasName);
                }
            }
        }

        return [.. aliases];
    }

    private static List<string> Compare(
        string file,
        SuppressionScanResult? baseline,
        SuppressionScanResult current)
    {
        var failures = new List<string>();
        foreach (var unresolvable in current.Unresolvable)
        {
            failures.Add(
                $"{file}({unresolvable.Line}): the suppression {unresolvable.Kind} argument `{unresolvable.Expression}` "
                + $"cannot be resolved (covering {unresolvable.Scope}), so the gate cannot verify what it hides. "
                + "Use a single string literal or constants the gate can read.");
        }

        if (current.Scopes.Count == 0) return failures;

        foreach (var ((rule, scope), count) in current.Scopes)
        {
            var baselineCount = baseline is not null
                && baseline.Scopes.TryGetValue((rule, scope), out var known)
                    ? known
                    : 0;
            if (count <= baselineCount) continue;

            var location = current.Lines.TryGetValue((rule, scope), out var line)
                ? $"{file}({line})"
                : file;
            failures.Add(baselineCount == 0
                ? $"{location}: adds a new {rule} suppression covering {scope}. Fix the finding instead of suppressing it."
                : $"{location}: adds another {rule} suppression covering {scope} (base: {baselineCount}, now: {count}). Fix the finding instead of suppressing it.");
        }

        return failures;
    }

    private static SuppressionScanResult Scan(
        string? source,
        string file,
        IReadOnlyCollection<string> gatedRules,
        CSharpCompilation? compilation,
        SyntaxTree? tree,
        IReadOnlyCollection<string>? predefinedSymbols,
        IReadOnlyCollection<string>? aliases)
    {
        var result = new SuppressionScanResult();
        if (string.IsNullOrEmpty(source)) return result;

        if (tree is null || compilation is null)
        {
            var maskedSource = Program.MaskLiteralsAndComments(source);
            var sourceLines = ConditionalCompilation.ReadLines(maskedSource);
            var conditionalStates = ConditionalCompilation.Analyze(sourceLines, predefinedSymbols);
            var parseOptions = predefinedSymbols is null
                ? new CSharpParseOptions(LanguageVersion.Preview)
                : new CSharpParseOptions(
                    LanguageVersion.Preview,
                    preprocessorSymbols: predefinedSymbols
                        .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
                        .Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal));
            var parseText = predefinedSymbols is null
                ? ConditionalCompilation.FlattenMaybeActive(source, sourceLines, conditionalStates)
                : source;
            tree = CSharpSyntaxTree.ParseText(
                SourceText.From(parseText),
                parseOptions,
                path: file);
            var trees = new List<SyntaxTree> { tree };
            if (aliases is { Count: > 0 })
            {
                var aliasSource = string.Join(
                    '\n',
                    aliases
                        .Where(alias => !string.IsNullOrWhiteSpace(alias))
                        .Distinct(StringComparer.Ordinal)
                        .Select(alias =>
                            $"global using {alias} = global::System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;"));
                trees.Add(
                    CSharpSyntaxTree.ParseText(
                        SourceText.From(aliasSource),
                        parseOptions,
                        path: "<project-aliases>.cs"));
            }

            compilation = RoslynReferences.CreateCompilation("SharpGateSuppressionScan", trees);
        }
        else
        {
            source = tree.GetText().ToString();
        }

        var masked = Program.MaskLiteralsAndComments(source);
        var lines = ConditionalCompilation.ReadLines(masked);
        var states = ConditionalCompilation.Analyze(lines, predefinedSymbols);
        var root = tree.GetRoot();
        var semanticModel = compilation.GetSemanticModel(tree);
        var anchors = BuildDeclarationAnchors(root, tree, lines, source);

        ScanPragmas(root, lines, states, source, gatedRules, anchors, result);
        ScanAttributes(
            root,
            tree,
            lines,
            states,
            semanticModel,
            gatedRules,
            anchors,
            result);

        return result;
    }

    private static void ScanPragmas(
        SyntaxNode root,
        IReadOnlyList<SourceLine> lines,
        IReadOnlyList<ConditionalLine> states,
        string source,
        IReadOnlyCollection<string> gatedRules,
        IReadOnlyList<DeclarationAnchor> anchors,
        SuppressionScanResult result)
    {
        var directives = new List<PragmaStatement>();
        var seenOffsets = new HashSet<int>();

        foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true))
        {
            if (!trivia.IsKind(SyntaxKind.PragmaWarningDirectiveTrivia)) continue;
            if (trivia.GetStructure() is not PragmaWarningDirectiveTriviaSyntax structure) continue;

            var lineIndex = ConditionalCompilation.LineIndexAt(lines, structure.SpanStart);
            if (lineIndex >= states.Count || !states[lineIndex].IsActive) continue;
            var line = lines[lineIndex];
            var match = PragmaDirectivePattern.Match(line.Text);
            if (!match.Success) continue;
            if (!seenOffsets.Add(line.Offset)) continue;

            directives.Add(
                new PragmaStatement(
                    line.Offset,
                    line.Depth,
                    states[lineIndex].Chain,
                    states[lineIndex].IsCertain,
                    structure.DisableOrRestoreKeyword.IsKind(SyntaxKind.DisableKeyword),
                    ParsePragmaRules(match.Groups["rules"].Value, gatedRules)));
        }

        for (var index = 0; index < lines.Count; index++)
        {
            if (index >= states.Count || !states[index].IsActive) continue;
            var line = lines[index];
            var match = PragmaDirectivePattern.Match(line.Text);
            if (!match.Success) continue;
            if (!seenOffsets.Add(line.Offset)) continue;

            directives.Add(
                new PragmaStatement(
                    line.Offset,
                    line.Depth,
                    states[index].Chain,
                    states[index].IsCertain,
                    match.Groups["action"].Value == "disable",
                    ParsePragmaRules(match.Groups["rules"].Value, gatedRules)));
        }

        foreach (var (rule, start, end, depth, context) in FindPragmaRegions(
                     directives,
                     gatedRules,
                     source.Length))
        {
            var covered = anchors
                .Where(anchor =>
                    !anchor.IsUsing
                    && anchor.Offset > start
                    && anchor.Offset < end
                    && anchor.Depth == depth)
                .ToList();
            var coveredUsings = anchors
                .Where(anchor =>
                    anchor.IsUsing
                    && anchor.Offset > start
                    && anchor.Offset < end
                    && anchor.Depth == depth)
                .ToList();

            foreach (var suppressedRule in ExpandRule(rule, gatedRules))
            {
                var identityScopes = suppressedRule == "IDE0005" && coveredUsings.Count > 0
                    ? coveredUsings
                    : covered;
                if (identityScopes.Count == 0)
                {
                    var enclosing = FindEnclosingDeclaration(anchors, start);
                    if (enclosing is null)
                    {
                        result.AddScope(
                            suppressedRule,
                            AppendContext(NoDeclaration, context),
                            line: null);
                    }
                    else
                    {
                        result.AddScope(
                            suppressedRule,
                            AppendContext(enclosing.Key, context),
                            enclosing.Line);
                    }

                    continue;
                }

                foreach (var scope in identityScopes)
                {
                    result.AddScope(
                        suppressedRule,
                        AppendContext(scope.Key, context),
                        scope.Line);
                }
            }
        }
    }

    private static void ScanAttributes(
        SyntaxNode root,
        SyntaxTree tree,
        IReadOnlyList<SourceLine> lines,
        IReadOnlyList<ConditionalLine> states,
        SemanticModel semanticModel,
        IReadOnlyCollection<string> gatedRules,
        IReadOnlyList<DeclarationAnchor> anchors,
        SuppressionScanResult result)
    {
        foreach (var attribute in root.DescendantNodes().OfType<AttributeSyntax>())
        {
            var lineIndex = ConditionalCompilation.LineIndexAt(lines, attribute.SpanStart);
            if (lineIndex >= states.Count || !states[lineIndex].IsActive) continue;

            var attributeType = ResolveAttributeType(semanticModel, attribute);
            if (attributeType is null || !IsSuppressMessageType(attributeType)) continue;

            var scopeAnchor = FindEnclosingDeclaration(anchors, attribute.SpanStart);
            var scope = scopeAnchor?.Key ?? NoDeclaration;
            var context = states[lineIndex].Chain;
            var line = LineAt(tree, attribute.SpanStart);

            var ruleArgument = FindRuleArgument(attribute);
            if (ruleArgument is null) continue;

            if (!TryEvaluateString(semanticModel, ruleArgument, out var ruleText))
            {
                result.Unresolvable.Add(
                    new UnresolvableSuppression(
                        line,
                        scope,
                        "rule",
                        ruleArgument.ToString()));
                continue;
            }

            var gatedIds = RuleIdInAttributePattern.Matches(ruleText)
                .Select(match => match.Groups["id"].Value)
                .Where(id => IsGatedRule(id, gatedRules))
                .ToList();
            if (gatedIds.Count == 0) continue;

            var identity = scope;
            var attributeTarget = (attribute.Parent as AttributeListSyntax)?.Target?
                .Identifier.ValueText ?? string.Empty;
            if (attributeTarget.Length > 0)
            {
                identity += $" attribute:{attributeTarget}";
            }

            var scopeArgument = FindNamedArgument(attribute, "Scope");
            if (scopeArgument is not null)
            {
                if (!TryEvaluateString(semanticModel, scopeArgument, out var scopeValue))
                {
                    result.Unresolvable.Add(
                        new UnresolvableSuppression(
                            line,
                            scope,
                            "Scope",
                            scopeArgument.ToString()));
                    continue;
                }

                identity += $" scope:{Compact(scopeValue)}";
            }

            var targetArgument = FindNamedArgument(attribute, "Target");
            if (targetArgument is not null)
            {
                if (!TryEvaluateString(semanticModel, targetArgument, out var targetValue))
                {
                    result.Unresolvable.Add(
                        new UnresolvableSuppression(
                            line,
                            scope,
                            "Target",
                            targetArgument.ToString()));
                    continue;
                }

                identity += $" target:{Compact(targetValue)}";
            }

            identity = AppendContext(identity, context);
            foreach (var id in gatedIds)
            {
                result.AddScope(id.ToUpperInvariant(), identity, scopeAnchor?.Line);
            }
        }
    }

    private static INamedTypeSymbol? ResolveAttributeType(SemanticModel model, AttributeSyntax attribute)
    {
        var attributeSymbol = model.GetSymbolInfo(attribute).Symbol;
        if (attributeSymbol is IMethodSymbol constructor) return constructor.ContainingType;
        if (attributeSymbol is INamedTypeSymbol attributeType) return attributeType;

        var nameSymbol = model.GetSymbolInfo(attribute.Name).Symbol;
        if (nameSymbol is INamedTypeSymbol nameType) return nameType;
        if (nameSymbol is IAliasSymbol aliasSymbol && aliasSymbol.Target is INamedTypeSymbol targetType)
        {
            return targetType;
        }

        if (attribute.Name is IdentifierNameSyntax identifier
            && model.GetAliasInfo(identifier) is { Target: INamedTypeSymbol aliasTarget })
        {
            return aliasTarget;
        }

        return model.GetTypeInfo(attribute.Name).Type as INamedTypeSymbol;
    }

    private static bool IsSuppressMessageType(INamedTypeSymbol type) =>
        type.Name == "SuppressMessageAttribute"
        && type.ContainingType is null
        && GetNamespace(type) == "System.Diagnostics.CodeAnalysis";

    private static string GetNamespace(ISymbol symbol)
    {
        var container = symbol.ContainingNamespace;
        return container is null || container.IsGlobalNamespace
            ? string.Empty
            : container.ToDisplayString();
    }

    private static ExpressionSyntax? FindRuleArgument(AttributeSyntax attribute)
    {
        var arguments = attribute.ArgumentList?.Arguments ?? default;
        ExpressionSyntax? checkId = null;
        var positional = new List<ExpressionSyntax>();

        foreach (var argument in arguments)
        {
            var name = argument.NameEquals?.Name.Identifier.ValueText
                ?? argument.NameColon?.Name.Identifier.ValueText;
            if (name is not null)
            {
                if (string.Equals(name, "checkId", StringComparison.Ordinal))
                {
                    checkId = argument.Expression;
                }
                else if (string.Equals(name, "category", StringComparison.Ordinal))
                {
                    positional.Add(argument.Expression);
                }

                continue;
            }

            positional.Add(argument.Expression);
        }

        return checkId ?? (positional.Count >= 2 ? positional[1] : null);
    }

    private static ExpressionSyntax? FindNamedArgument(AttributeSyntax attribute, string name)
    {
        var arguments = attribute.ArgumentList?.Arguments ?? default;
        foreach (var argument in arguments)
        {
            var argumentName = argument.NameEquals?.Name.Identifier.ValueText
                ?? argument.NameColon?.Name.Identifier.ValueText;
            if (string.Equals(argumentName, name, StringComparison.Ordinal))
            {
                return argument.Expression;
            }
        }

        return null;
    }

    private static bool TryEvaluateString(
        SemanticModel model,
        ExpressionSyntax expression,
        out string value)
    {
        value = string.Empty;

        if (expression is InvocationExpressionSyntax invocation
            && invocation.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" })
        {
            return false;
        }

        foreach (var token in expression.DescendantTokens())
        {
            if (token.Text.Contains('\n', StringComparison.Ordinal)
                && token.Text.StartsWith("\"\"\"", StringComparison.Ordinal))
            {
                return false;
            }

            if (token.GetDiagnostics().Any(diagnostic =>
                    diagnostic.Severity == DiagnosticSeverity.Error))
            {
                return false;
            }
        }

        if (expression.GetDiagnostics().Any(diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Error))
        {
            return false;
        }

        var constant = model.GetConstantValue(expression);
        if (!constant.HasValue || constant.Value is not string stringValue)
        {
            return false;
        }

        value = stringValue;
        return true;
    }

    private static List<DeclarationAnchor> BuildDeclarationAnchors(
        SyntaxNode root,
        SyntaxTree tree,
        IReadOnlyList<SourceLine> lines,
        string source)
    {
        var anchors = new List<DeclarationAnchor>();

        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case UsingDirectiveSyntax usingDirective:
                {
                    var start = usingDirective.UsingKeyword.Span.End;
                    var end = usingDirective.SemicolonToken.SpanStart;
                    if (end < start) continue;
                    var key = UsingScopePrefix + Compact(source[start..end]);
                    AddAnchor(
                        anchors,
                        tree,
                        lines,
                        usingDirective.UsingKeyword.SpanStart,
                        usingDirective.Span.Start,
                        usingDirective.Span.End,
                        key,
                        isUsing: true);
                    break;
                }
                case BaseTypeDeclarationSyntax typeDeclaration:
                {
                    var name = typeDeclaration.Identifier.ValueText;
                    var namespaceName = GetNamespace(typeDeclaration);
                    var outerTypePath = GetTypePath(typeDeclaration);
                    var path = JoinPath(namespaceName, outerTypePath);
                    var key = $"type:{JoinPath(path, name)}";
                    var offset = DeclarationAnchorOffset(typeDeclaration, typeDeclaration.AttributeLists);
                    AddAnchor(
                        anchors,
                        tree,
                        lines,
                        offset,
                        typeDeclaration.Span.Start,
                        typeDeclaration.Span.End,
                        key,
                        isUsing: false);
                    break;
                }
                case MethodDeclarationSyntax method when method.Parent is TypeDeclarationSyntax:
                {
                    var key = MemberKey(method, method.Identifier.ValueText, method.ParameterList);
                    var offset = DeclarationAnchorOffset(method, method.AttributeLists);
                    AddAnchor(
                        anchors,
                        tree,
                        lines,
                        offset,
                        method.Span.Start,
                        method.Span.End,
                        key,
                        isUsing: false);
                    break;
                }
                case ConstructorDeclarationSyntax constructor
                    when constructor.Parent is TypeDeclarationSyntax:
                {
                    var key = MemberKey(constructor, constructor.Identifier.ValueText, constructor.ParameterList);
                    var offset = DeclarationAnchorOffset(constructor, constructor.AttributeLists);
                    AddAnchor(
                        anchors,
                        tree,
                        lines,
                        offset,
                        constructor.Span.Start,
                        constructor.Span.End,
                        key,
                        isUsing: false);
                    break;
                }
                case DestructorDeclarationSyntax destructor
                    when destructor.Parent is TypeDeclarationSyntax:
                {
                    var key = MemberKey(
                        destructor,
                        "~" + destructor.Identifier.ValueText,
                        parameterList: null);
                    var offset = DeclarationAnchorOffset(destructor, destructor.AttributeLists);
                    AddAnchor(
                        anchors,
                        tree,
                        lines,
                        offset,
                        destructor.Span.Start,
                        destructor.Span.End,
                        key,
                        isUsing: false);
                    break;
                }
                case OperatorDeclarationSyntax operatorDeclaration
                    when operatorDeclaration.Parent is TypeDeclarationSyntax:
                {
                    var key = MemberKey(
                        operatorDeclaration,
                        "operator" + Compact(operatorDeclaration.OperatorToken.Text),
                        operatorDeclaration.ParameterList);
                    var offset = DeclarationAnchorOffset(operatorDeclaration, operatorDeclaration.AttributeLists);
                    AddAnchor(
                        anchors,
                        tree,
                        lines,
                        offset,
                        operatorDeclaration.Span.Start,
                        operatorDeclaration.Span.End,
                        key,
                        isUsing: false);
                    break;
                }
                case ConversionOperatorDeclarationSyntax conversion
                    when conversion.Parent is TypeDeclarationSyntax:
                {
                    var key = MemberKey(
                        conversion,
                        "operator" + Compact(conversion.Type.ToString()),
                        conversion.ParameterList);
                    var offset = DeclarationAnchorOffset(conversion, conversion.AttributeLists);
                    AddAnchor(
                        anchors,
                        tree,
                        lines,
                        offset,
                        conversion.Span.Start,
                        conversion.Span.End,
                        key,
                        isUsing: false);
                    break;
                }
                case PropertyDeclarationSyntax property when property.Parent is TypeDeclarationSyntax:
                {
                    var key = MemberKey(property, property.Identifier.ValueText, parameterList: null);
                    var offset = DeclarationAnchorOffset(property, property.AttributeLists);
                    AddAnchor(
                        anchors,
                        tree,
                        lines,
                        offset,
                        property.Span.Start,
                        property.Span.End,
                        key,
                        isUsing: false);
                    break;
                }
                case EventDeclarationSyntax eventDeclaration
                    when eventDeclaration.Parent is TypeDeclarationSyntax:
                {
                    var key = MemberKey(eventDeclaration, eventDeclaration.Identifier.ValueText, parameterList: null);
                    var offset = DeclarationAnchorOffset(eventDeclaration, eventDeclaration.AttributeLists);
                    AddAnchor(
                        anchors,
                        tree,
                        lines,
                        offset,
                        eventDeclaration.Span.Start,
                        eventDeclaration.Span.End,
                        key,
                        isUsing: false);
                    break;
                }
                case IndexerDeclarationSyntax indexer when indexer.Parent is TypeDeclarationSyntax:
                {
                    var key = MemberKey(indexer, "this", indexer.ParameterList);
                    var offset = DeclarationAnchorOffset(indexer, indexer.AttributeLists);
                    AddAnchor(
                        anchors,
                        tree,
                        lines,
                        offset,
                        indexer.Span.Start,
                        indexer.Span.End,
                        key,
                        isUsing: false);
                    break;
                }
                case BaseFieldDeclarationSyntax field when field.Parent is TypeDeclarationSyntax:
                {
                    var offset = DeclarationAnchorOffset(field, field.AttributeLists);
                    var namespaceName = GetNamespace(field);
                    var typePath = GetTypePath(field);
                    var prefix = JoinPath(namespaceName, typePath);
                    foreach (var variable in field.Declaration.Variables)
                    {
                        var key = $"field:{JoinPath(prefix, variable.Identifier.ValueText)}";
                        AddAnchor(
                            anchors,
                            tree,
                            lines,
                            offset,
                            field.Span.Start,
                            field.Span.End,
                            key,
                            isUsing: false);
                    }

                    break;
                }
            }
        }

        return anchors;
    }

    private static void AddAnchor(
        List<DeclarationAnchor> anchors,
        SyntaxTree tree,
        IReadOnlyList<SourceLine> lines,
        int offset,
        int nodeSpanStart,
        int nodeSpanEnd,
        string key,
        bool isUsing)
    {
        var lineIndex = ConditionalCompilation.LineIndexAt(lines, offset);
        var depth = lineIndex < lines.Count ? lines[lineIndex].Depth : 0;
        anchors.Add(
            new DeclarationAnchor(
                offset,
                depth,
                LineAt(tree, offset),
                key,
                nodeSpanStart,
                nodeSpanEnd,
                isUsing));
    }

    private static int DeclarationAnchorOffset(
        SyntaxNode node,
        SyntaxList<AttributeListSyntax> attributeLists)
    {
        var attributeEnd = attributeLists.Count == 0 ? 0 : attributeLists[^1].Span.End;
        foreach (var token in node.DescendantTokens())
        {
            if (token.SpanStart >= attributeEnd)
            {
                return token.SpanStart;
            }
        }

        return node.SpanStart;
    }

    private static string MemberKey(
        SyntaxNode member,
        string name,
        SyntaxNode? parameterList)
    {
        var namespaceName = GetNamespace(member);
        var typePath = GetTypePath(member);
        var prefix = JoinPath(namespaceName, typePath);
        var signature = parameterList is null ? string.Empty : Compact(parameterList.ToString());
        return $"member:{JoinPath(prefix, name)}{signature}";
    }

    private static string GetNamespace(SyntaxNode node) =>
        string.Join(
            '.',
            node.Ancestors()
                .OfType<BaseNamespaceDeclarationSyntax>()
                .Reverse()
                .Select(namespaceDeclaration => Compact(string.Concat(
                    namespaceDeclaration.Name.DescendantTokens().Select(token => token.Text))))
                .Where(name => name.Length > 0));

    private static string GetTypePath(SyntaxNode node) =>
        string.Join(
            '.',
            node.Ancestors()
                .OfType<TypeDeclarationSyntax>()
                .Reverse()
                .Select(type => type.Identifier.ValueText)
                .Where(name => name.Length > 0));

    private static string JoinPath(string prefix, string name) =>
        prefix.Length == 0 ? name : $"{prefix}.{name}";

    private static string AppendContext(string scope, string context) =>
        context.Length == 0 ? scope : $"{scope} [{context}]";

    private static string Compact(string text) =>
        new(text.Where(character => !char.IsWhiteSpace(character)).ToArray());

    private static int LineAt(SyntaxTree tree, int offset)
    {
        var text = tree.GetText();
        var position = Math.Clamp(offset, 0, text.Length);
        return text.Lines.GetLineFromPosition(position).LineNumber + 1;
    }

    private static DeclarationAnchor? FindEnclosingDeclaration(
        IReadOnlyList<DeclarationAnchor> anchors,
        int offset) =>
        anchors
            .Where(anchor => anchor.NodeSpanStart <= offset && offset <= anchor.NodeSpanEnd)
            .OrderBy(anchor => anchor.NodeSpanEnd - anchor.NodeSpanStart)
            .ThenBy(anchor => anchor.NodeSpanStart)
            .FirstOrDefault();

    private static List<(string Rule, int Start, int End, int Depth, string Context)> FindPragmaRegions(
        IReadOnlyList<PragmaStatement> directives,
        IReadOnlyCollection<string> gatedRules,
        int codeLength)
    {
        var open = new Dictionary<string, Stack<(int Start, int Depth, string Context)>>(StringComparer.Ordinal);
        var regions = new List<(string Rule, int Start, int End, int Depth, string Context)>();
        foreach (var directive in directives.OrderBy(directive => directive.Offset))
        {
            if (directive.IsDisable)
            {
                var openedRules = directive.Rules.Contains(AnySuppression) ? gatedRules : directive.Rules;
                foreach (var rule in openedRules)
                {
                    if (!open.TryGetValue(rule, out var stack))
                    {
                        stack = new Stack<(int Start, int Depth, string Context)>();
                        open[rule] = stack;
                    }

                    stack.Push((directive.Offset, directive.Depth, directive.Context));
                }

                continue;
            }

            if (!directive.IsCertain) continue;

            var closingRules = directive.Rules.Contains(AnySuppression)
                ? open.Keys.ToList()
                : directive.Rules;
            foreach (var rule in closingRules)
            {
                if (!open.TryGetValue(rule, out var stack)) continue;

                while (stack.Count > 0)
                {
                    var (start, depth, context) = stack.Pop();
                    regions.Add((rule, start, directive.Offset, depth, context));
                }
            }
        }

        foreach (var (rule, stack) in open)
        {
            while (stack.Count > 0)
            {
                var (start, depth, context) = stack.Pop();
                regions.Add((rule, start, codeLength, depth, context));
            }
        }

        return regions;
    }

    private static List<string> ParsePragmaRules(
        string arguments,
        IReadOnlyCollection<string> gatedRules)
    {
        var ids = arguments.Split(
            [',', ' ', '\t'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (ids.Length == 0)
        {
            return [AnySuppression];
        }

        return ids.Where(id => IsGatedRule(id, gatedRules)).Select(id => id.ToUpperInvariant()).ToList();
    }

    private static IEnumerable<string> ExpandRule(string rule, IReadOnlyCollection<string> gatedRules) =>
        rule == AnySuppression ? gatedRules : [rule];

    private static bool IsGatedRule(string rule, IReadOnlyCollection<string> gatedRules) =>
        gatedRules.Contains(rule, StringComparer.OrdinalIgnoreCase);
}
