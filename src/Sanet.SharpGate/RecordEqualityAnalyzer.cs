using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Sanet.SharpGate;

internal static class RecordEqualityAnalyzer
{
    internal static readonly HashSet<string> SuspiciousRecordEqualityTypes = new(StringComparer.Ordinal)
    {
        "List", "LinkedList", "Dictionary", "SortedDictionary", "SortedList",
        "HashSet", "SortedSet", "Queue", "Stack",
        "ConcurrentBag", "ConcurrentDictionary", "ConcurrentQueue", "ConcurrentStack",
        "ObservableCollection", "ReadOnlyCollection", "Collection", "KeyedCollection",
        "ArrayList", "Hashtable", "BitArray",
        "IList", "ICollection", "IEnumerable", "IReadOnlyList", "IReadOnlyCollection",
        "ISet", "IReadOnlySet", "IDictionary", "IReadOnlyDictionary", "ILookup", "IGrouping",
        "ImmutableArray", "ImmutableList", "ImmutableDictionary", "ImmutableHashSet",
        "ImmutableSortedDictionary", "ImmutableSortedSet", "ImmutableQueue", "ImmutableStack",
        "FrozenSet", "FrozenDictionary"
    };

    private sealed record RecordIdentity(
        int Scope,
        string Namespace,
        string ContainingType,
        string Name,
        int Arity);

    private sealed record RecordMemberCandidate(int Line, string Member, string Type);

    private sealed class ParsedRecord(
        int fileIndex,
        int line,
        RecordIdentity identity,
        bool hasCustomEquality,
        List<RecordMemberCandidate> members)
    {
        public int FileIndex { get; } = fileIndex;

        public int Line { get; } = line;

        public RecordIdentity Identity { get; } = identity;

        public bool HasCustomEquality { get; } = hasCustomEquality;

        public List<RecordMemberCandidate> Members { get; } = members;
    }

    public static List<(int Line, string Record, string Member, string Type)> FindSuspiciousRecordMembers(
        string? source) =>
        FindSuspiciousRecordMembersInSources([source])
            .Select(finding => (finding.Line, finding.Record, finding.Member, finding.Type))
            .ToList();

    public static List<(int FileIndex, int Line, string Record, string Member, string Type)>
        FindSuspiciousRecordMembersInSources(
            IReadOnlyList<string?> sources,
            IReadOnlyList<int>? sourceScopes = null,
            IReadOnlyCollection<string>? predefinedSymbols = null,
            IReadOnlyCollection<string>? globalUsings = null)
    {
        var records = ParseRecords(sources, sourceScopes, predefinedSymbols, globalUsings);
        var explicitEqualityRecords = records
            .Where(record => record.HasCustomEquality)
            .Select(record => record.Identity)
            .ToHashSet();

        var results = new List<(int FileIndex, int Line, string Record, string Member, string Type)>();
        var seen = new HashSet<(int FileIndex, RecordIdentity Identity, string Member)>();
        foreach (var record in records)
        {
            if (explicitEqualityRecords.Contains(record.Identity)) continue;

            foreach (var member in record.Members)
            {
                if (!seen.Add((record.FileIndex, record.Identity, member.Member))) continue;
                results.Add((record.FileIndex, member.Line, record.Identity.Name, member.Member, member.Type));
            }
        }

        return results;
    }

    public static List<(int FileIndex, int Line, string Record, string Member, string Type)>
        FindSuspiciousRecordMembersInChanges(
            IReadOnlyList<string?> headSources,
            IReadOnlyList<int> headScopes,
            IReadOnlyList<string?> baseTouchedSources,
            IReadOnlyList<int> baseTouchedScopes,
            IReadOnlySet<int> analyzedFileIndices,
            IReadOnlyCollection<string>? headPredefinedSymbols = null,
            IReadOnlyCollection<string>? basePredefinedSymbols = null,
            IReadOnlyCollection<string>? headGlobalUsings = null,
            IReadOnlyCollection<string>? baseGlobalUsings = null)
    {
        var records = ParseRecords(headSources, headScopes, headPredefinedSymbols, headGlobalUsings);
        var headEquality = records
            .Where(record => record.HasCustomEquality)
            .Select(record => record.Identity)
            .ToHashSet();
        var baseEquality = ParseRecords(
                baseTouchedSources,
                baseTouchedScopes,
                basePredefinedSymbols,
                baseGlobalUsings)
            .Where(record => record.HasCustomEquality)
            .Select(record => record.Identity)
            .ToHashSet();
        var removedEqualityRecords = baseEquality
            .Where(identity => !headEquality.Contains(identity))
            .ToHashSet();

        var results = new List<(int FileIndex, int Line, string Record, string Member, string Type)>();
        var seen = new HashSet<(int FileIndex, RecordIdentity Identity, string Member)>();
        foreach (var record in records)
        {
            if (headEquality.Contains(record.Identity)) continue;
            if (!analyzedFileIndices.Contains(record.FileIndex)
                && !removedEqualityRecords.Contains(record.Identity))
            {
                continue;
            }

            foreach (var member in record.Members)
            {
                if (!seen.Add((record.FileIndex, record.Identity, member.Member))) continue;
                results.Add((record.FileIndex, member.Line, record.Identity.Name, member.Member, member.Type));
            }
        }

        return results;
    }

    private static List<ParsedRecord> ParseRecords(
        IReadOnlyList<string?> sources,
        IReadOnlyList<int>? sourceScopes,
        IReadOnlyCollection<string>? predefinedSymbols,
        IReadOnlyCollection<string>? globalUsings)
    {
        var records = new List<ParsedRecord>();
        var parsedFiles = new List<(int FileIndex, int Scope, SyntaxTree Tree)>();
        var symbols = predefinedSymbols?
            .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var parseOptions = symbols is null
            ? new CSharpParseOptions(LanguageVersion.Preview)
            : new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: symbols);

        for (var fileIndex = 0; fileIndex < sources.Count; fileIndex++)
        {
            var source = sources[fileIndex];
            if (string.IsNullOrEmpty(source)) continue;
            var scope = sourceScopes is not null && fileIndex < sourceScopes.Count
                ? sourceScopes[fileIndex]
                : 0;

            string sourceToParse;
            if (predefinedSymbols is null)
            {
                var masked = Program.MaskLiteralsAndComments(source);
                var lines = ConditionalCompilation.ReadLines(masked);
                var states = ConditionalCompilation.Analyze(lines, predefinedSymbols: null);
                sourceToParse = ConditionalCompilation.FlattenMaybeActive(source, lines, states);
            }
            else
            {
                sourceToParse = source;
            }

            var tree = CSharpSyntaxTree.ParseText(
                SourceText.From(sourceToParse),
                parseOptions,
                path: $"source-{fileIndex}.cs");
            parsedFiles.Add((fileIndex, scope, tree));
        }

        if (parsedFiles.Count == 0) return records;

        var trees = parsedFiles.Select(file => file.Tree).ToList();
        if (globalUsings is { Count: > 0 })
        {
            var globalUsingSource = string.Join(
                '\n',
                globalUsings.Where(usingLine => !string.IsNullOrWhiteSpace(usingLine)));
            if (globalUsingSource.Length > 0)
            {
                trees.Add(
                    CSharpSyntaxTree.ParseText(
                        SourceText.From(globalUsingSource),
                        parseOptions,
                        path: "<global-usings>.cs"));
            }
        }

        var compilation = RoslynReferences.CreateCompilation("SharpGateRecordAnalysis", trees);

        foreach (var (fileIndex, scope, tree) in parsedFiles)
        {
            var root = tree.GetRoot();
            var semanticModel = compilation.GetSemanticModel(tree);
            foreach (var declaration in root.DescendantNodes().OfType<RecordDeclarationSyntax>())
            {
                if (declaration.TypeParameterList is null && declaration.ParameterList is null
                    && declaration.OpenBraceToken.IsMissing && declaration.SemicolonToken.IsMissing)
                {
                    continue;
                }

                var name = declaration.Identifier.ValueText;
                var line = LineAt(tree, declaration.Identifier.SpanStart);
                var identity = new RecordIdentity(
                    scope,
                    GetNamespace(declaration),
                    GetContainingTypePath(declaration),
                    name,
                    declaration.TypeParameterList?.Parameters.Count ?? 0);
                var members = new List<RecordMemberCandidate>();
                var seenMembers = new HashSet<string>(StringComparer.Ordinal);

                if (declaration.ParameterList is not null)
                {
                    foreach (var parameter in declaration.ParameterList.Parameters)
                    {
                        if (parameter.Type is null) continue;
                        var typeInfo = semanticModel.GetTypeInfo(parameter.Type).Type;
                        if (!IsSuspiciousType(parameter.Type, typeInfo)) continue;
                        var memberName = parameter.Identifier.ValueText;
                        if (seenMembers.Add(memberName))
                        {
                            members.Add(
                                new RecordMemberCandidate(
                                    line,
                                    memberName,
                                    Compact(parameter.Type.ToString())));
                        }
                    }
                }

                var hasCustomEquality = false;
                foreach (var member in declaration.Members)
                {
                    if (!hasCustomEquality && IsCustomEquality(member, name))
                    {
                        hasCustomEquality = true;
                    }

                    switch (member)
                    {
                        case FieldDeclarationSyntax field:
                        {
                            if (field.Modifiers.Any(SyntaxKind.StaticKeyword)
                                || field.Modifiers.Any(SyntaxKind.ConstKeyword))
                            {
                                continue;
                            }

                            var typeInfo = semanticModel.GetTypeInfo(field.Declaration.Type).Type;
                            if (!IsSuspiciousType(field.Declaration.Type, typeInfo)) continue;
                            var type = Compact(field.Declaration.Type.ToString());
                            var memberLine = LineAt(tree, field.Declaration.Type.SpanStart);
                            foreach (var variable in field.Declaration.Variables)
                            {
                                var memberName = variable.Identifier.ValueText;
                                if (seenMembers.Add(memberName))
                                {
                                    members.Add(
                                        new RecordMemberCandidate(memberLine, memberName, type));
                                }
                            }

                            break;
                        }
                        case PropertyDeclarationSyntax property:
                        {
                            if (property.Modifiers.Any(SyntaxKind.StaticKeyword)) continue;
                            if (!PropertyHasBackingStorage(property)) continue;
                            var typeInfo = semanticModel.GetTypeInfo(property.Type).Type;
                            if (!IsSuspiciousType(property.Type, typeInfo)) continue;
                            var memberName = property.Identifier.ValueText;
                            if (seenMembers.Add(memberName))
                            {
                                members.Add(
                                    new RecordMemberCandidate(
                                        LineAt(tree, property.Identifier.SpanStart),
                                        memberName,
                                        Compact(property.Type.ToString())));
                            }

                            break;
                        }
                    }
                }

                records.Add(new ParsedRecord(fileIndex, line, identity, hasCustomEquality, members));
            }
        }

        return records;
    }

    private static bool IsCustomEquality(MemberDeclarationSyntax member, string recordName)
    {
        if (member is OperatorDeclarationSyntax operatorDeclaration
            && (operatorDeclaration.OperatorToken.IsKind(SyntaxKind.EqualsEqualsToken)
                || operatorDeclaration.OperatorToken.IsKind(SyntaxKind.ExclamationEqualsToken)))
        {
            return true;
        }

        if (member is not MethodDeclarationSyntax method) return false;
        if (method.Identifier.ValueText != "Equals") return false;
        if (!IsBoolType(method.ReturnType)) return false;
        if (method.ParameterList.Parameters.Count != 1) return false;

        var parameterType = method.ParameterList.Parameters[0].Type;
        return parameterType is not null
               && string.Equals(GetSimpleTypeName(parameterType), recordName, StringComparison.Ordinal);
    }

    private static bool IsBoolType(TypeSyntax type)
    {
        var unwrapped = UnwrapNullable(type);
        if (unwrapped is PredefinedTypeSyntax predefined)
        {
            return predefined.Keyword.IsKind(SyntaxKind.BoolKeyword);
        }

        return string.Equals(GetSimpleTypeName(unwrapped), "Boolean", StringComparison.Ordinal);
    }

    private static bool PropertyHasBackingStorage(PropertyDeclarationSyntax property)
    {
        if (property.ExpressionBody is not null) return false;
        if (property.AccessorList is null) return false;

        foreach (var accessor in property.AccessorList.Accessors)
        {
            if (accessor.Body is null && accessor.ExpressionBody is null)
            {
                return true;
            }

            var node = (SyntaxNode?)accessor.Body ?? accessor.ExpressionBody;
            if (node is not null
                && node.DescendantTokens().Any(token =>
                    token.IsKind(SyntaxKind.FieldKeyword)
                    || (token.IsKind(SyntaxKind.IdentifierToken)
                        && string.Equals(token.ValueText, "field", StringComparison.Ordinal))))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSuspiciousType(TypeSyntax typeSyntax, ITypeSymbol? resolved)
    {
        var unwrappedSyntax = UnwrapNullable(typeSyntax);
        if (unwrappedSyntax is ArrayTypeSyntax) return true;
        if (resolved is IArrayTypeSymbol) return true;

        if (resolved is INamedTypeSymbol nullable
            && nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            && nullable.TypeArguments.Length == 1)
        {
            var inner = nullable.TypeArguments[0];
            if (inner.TypeKind != TypeKind.Error)
            {
                return IsKnownCollectionType(inner);
            }

            return SuspiciousRecordEqualityTypes.Contains(GetSimpleTypeName(unwrappedSyntax));
        }

        if (resolved is INamedTypeSymbol named && named.TypeKind != TypeKind.Error)
        {
            return IsKnownCollectionType(named);
        }

        return SuspiciousRecordEqualityTypes.Contains(GetSimpleTypeName(unwrappedSyntax));
    }

    private static bool IsKnownCollectionType(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol) return true;
        if (type is not INamedTypeSymbol named || named.TypeKind == TypeKind.Error) return false;
        if (named.TypeKind == TypeKind.TypeParameter) return false;
        var namespaceName = named.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return (namespaceName.StartsWith("System.Collections", StringComparison.Ordinal)
                || string.Equals(namespaceName, "System.Linq", StringComparison.Ordinal))
               && SuspiciousRecordEqualityTypes.Contains(named.Name);
    }

    private static TypeSyntax UnwrapNullable(TypeSyntax typeSyntax) =>
        typeSyntax is NullableTypeSyntax nullable ? nullable.ElementType : typeSyntax;

    private static string GetSimpleTypeName(TypeSyntax type)
    {
        type = UnwrapNullable(type);
        return type switch
        {
            GenericNameSyntax generic => generic.Identifier.ValueText,
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            QualifiedNameSyntax qualified => GetSimpleTypeName(qualified.Right),
            AliasQualifiedNameSyntax aliasQualified => GetSimpleTypeName(aliasQualified.Name),
            PredefinedTypeSyntax predefined => predefined.Keyword.ValueText,
            _ => string.Empty
        };
    }

    private static string Compact(string text) =>
        new(text.Where(character => !char.IsWhiteSpace(character)).ToArray());

    private static string GetNamespace(SyntaxNode node) =>
        string.Join(
            '.',
            node.Ancestors()
                .OfType<BaseNamespaceDeclarationSyntax>()
                .Reverse()
                .Select(namespaceDeclaration => Compact(string.Concat(
                    namespaceDeclaration.Name.DescendantTokens().Select(token => token.Text))))
                .Where(name => name.Length > 0));

    private static string GetContainingTypePath(SyntaxNode node) =>
        string.Join(
            '.',
            node.Ancestors()
                .OfType<TypeDeclarationSyntax>()
                .Reverse()
                .Select(type => type.TypeParameterList is { Parameters.Count: > 0 } parameters
                    ? $"{type.Identifier.ValueText}`{parameters.Parameters.Count}"
                    : type.Identifier.ValueText)
                .Where(name => name.Length > 0));

    private static int LineAt(SyntaxTree tree, int offset)
    {
        var text = tree.GetText();
        var position = Math.Clamp(offset, 0, text.Length);
        return text.Lines.GetLineFromPosition(position).LineNumber + 1;
    }
}
