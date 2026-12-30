using Shouldly;

namespace Sanet.SharpGate.Tests;

public class SuppressionScanTests
{
    private static SortedDictionary<(string Rule, string Scope), int> Suppressions(
        string? source,
        IReadOnlyCollection<string>? gatedRules = null) =>
        Program.SuppressionScopes(source, gatedRules ?? TestRules.Gated);

    private static List<string> FindSuppressionsIn(
        string file,
        string? baselineSource,
        string currentSource,
        IReadOnlyCollection<string>? projectAliases = null,
        IReadOnlyCollection<string>? baselineProjectAliases = null,
        IReadOnlyCollection<string>? gatedRules = null) =>
        Program.FindNewSuppressionsIn(
            file,
            baselineSource,
            currentSource,
            gatedRules ?? TestRules.Gated,
            projectAliases,
            baselineProjectAliases);

    [Fact]
    public void SuppressionScopes_MultilineAttribute_AttributesTheRuleToTheFollowingType()
    {
        const string source = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage(
                "Maintainability",
                "CA1506:Avoid excessive class coupling",
                Justification = "fixture")]
            public class Example
            {
            }
            """;

        var scopes = Suppressions(source);

        scopes.ShouldContainKey(("CA1506", "type:Example"));
    }

    [Fact]
    public void SuppressionScopes_AttributeFollowedByAnotherAttributeInTheSameList_IsDetected()
    {
        const string source = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1506:Avoid excessive class coupling"), System.Obsolete]
            public class Example
            {
            }
            """;

        var scopes = Suppressions(source);

        scopes.ShouldContainKey(("CA1506", "type:Example"));
    }

    [Fact]
    public void SuppressionScopes_CommentMarkersInsideStringLiterals_DoNotHideTheAttribute()
    {
        const string source = """
            public class Example
            {
                private const string Open = "/*";

                [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1506:Avoid excessive class coupling")]
                public void Run() { }

                private const string Close = "*/";
            }
            """;

        var scopes = Suppressions(source);

        scopes.ShouldContainKey(("CA1506", "member:Example.Run()"));
    }

    [Fact]
    public void SuppressionScopes_CommentedOutDirective_IsIgnored()
    {
        const string source = """
            public class Example
            {
                // #pragma warning disable CA1506
                /* #pragma warning disable S3776 */
                public void Run() { }
            }
            """;

        Suppressions(source).ShouldBeEmpty();
    }

    [Fact]
    public void SuppressionScopes_DirectiveWithoutRuleIds_SuppressesEveryGatedRule()
    {
        const string source = """
            public class Example
            {
            #pragma warning disable
                public void Run() { }
            #pragma warning restore
            }
            """;

        var scopes = Suppressions(source);

        scopes.ShouldContainKey(("CA1501", "member:Example.Run()"));
        scopes.ShouldContainKey(("CA1502", "member:Example.Run()"));
        scopes.ShouldContainKey(("CA1505", "member:Example.Run()"));
        scopes.ShouldContainKey(("CA1506", "member:Example.Run()"));
        scopes.ShouldContainKey(("IDE0005", "member:Example.Run()"));
        scopes.ShouldContainKey(("S3776", "member:Example.Run()"));
    }

    [Fact]
    public void FindNewSuppressionsIn_NewIde0005Suppression_Fails()
    {
        const string baseline = """
            using System;

            public class Example
            {
            }
            """;
        const string current = """
            using System;

            #pragma warning disable IDE0005
            public class Example
            {
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("IDE0005");
    }

    [Fact]
    public void FindNewSuppressionsIn_NewIde0005AttributeSuppression_Fails()
    {
        const string source = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0005:Remove unnecessary using directives")]
            public class Example
            {
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, source);

        failures.ShouldHaveSingleItem().ShouldContain("IDE0005");
    }

    [Fact]
    public void SuppressionScopes_ExplicitRuleSet_RecordsOnlyThoseRules()
    {
        const string source = """
            public class Example
            {
            #pragma warning disable CA1506 IDE0005
                public void Run() { }
            #pragma warning restore
            }
            """;

        var scopes = Suppressions(source, ["IDE0005"]);

        scopes.ShouldContainKey(("IDE0005", "member:Example.Run()"));
        scopes.ShouldNotContainKey(("CA1506", "member:Example.Run()"));
    }

    [Fact]
    public void FindNewSuppressionsIn_StyleOnlyRuleSet_IgnoresAnalyzerSuppressions()
    {
        const string current = """
            public class Example
            {
            #pragma warning disable CA1506
                public void Run() { }
            #pragma warning restore CA1506
            }
            """;

        FindSuppressionsIn("Example.cs", null, current, gatedRules: ["IDE0005"])
            .ShouldBeEmpty();
    }

    [Fact]
    public void FindNewSuppressionsIn_StyleOnlyRuleSet_IgnoresUnresolvableArgumentsOfNonGatedRules()
    {
        const string current = """
            [assembly: System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Scope = RuleIds.Scope, Target = "~M:Example.Run")]
            """;

        FindSuppressionsIn("GlobalSuppressions.cs", null, current, gatedRules: ["IDE0005"])
            .ShouldBeEmpty();
    }

    [Fact]
    public void FindNewSuppressionsIn_StyleOnlyRuleSet_StillFailsForUnresolvableGatedRuleArguments()
    {
        const string current = """
            [assembly: System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0005:Remove unnecessary using directives", Scope = RuleIds.Scope, Target = "~M:Example.Run")]
            """;

        var failures = FindSuppressionsIn(
            "GlobalSuppressions.cs", null, current, gatedRules: ["IDE0005"]);

        failures.ShouldHaveSingleItem().ShouldContain("Scope");
    }

    [Fact]
    public void FindNewSuppressionsIn_ExtendingIde0005RegionOverAnotherUsingDirective_Fails()
    {
        const string baseline = """
            #pragma warning disable IDE0005
            using System;
            #pragma warning restore IDE0005
            using System.Linq;

            public class Example
            {
            }
            """;
        const string current = """
            #pragma warning disable IDE0005
            using System;
            using System.Linq;
            #pragma warning restore IDE0005

            public class Example
            {
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("using:System.Linq");
        failures[0].ShouldContain("Example.cs(3)");
    }

    [Fact]
    public void FindNewSuppressionsIn_UnchangedIde0005RegionOverAUsingDirective_Passes()
    {
        const string source = """
            #pragma warning disable IDE0005
            using System;
            #pragma warning restore IDE0005
            """;

        FindSuppressionsIn("Example.cs", source, source).ShouldBeEmpty();
    }

    [Fact]
    public void FindNewSuppressionsIn_CommentAddedInsideUsingDirective_Passes()
    {
        const string baseline = """
            #pragma warning disable IDE0005
            using System;
            #pragma warning restore IDE0005
            """;
        const string current = """
            #pragma warning disable IDE0005
            using /*comment*/ System;
            #pragma warning restore IDE0005
            """;

        FindSuppressionsIn("Example.cs", baseline, current).ShouldBeEmpty();
    }

    [Fact]
    public void FindNewSuppressionsIn_CommentAddedInsideParameterList_Passes()
    {
        const string baseline = """
            public class Example
            {
            #pragma warning disable S3776
                public void Run(int value) { }
            #pragma warning restore S3776
            }
            """;
        const string current = """
            public class Example
            {
            #pragma warning disable S3776
                public void Run(/*comment*/ int value) { }
            #pragma warning restore S3776
            }
            """;

        FindSuppressionsIn("Example.cs", baseline, current).ShouldBeEmpty();
    }

    [Fact]
    public void SuppressionScopes_PragmaOverAField_AttributesTheRuleToTheField()
    {
        const string source = """
            public class Example
            {
            #pragma warning disable IDE0300
                private readonly int[] _first = [1];
            #pragma warning restore IDE0300
            }
            """;

        var scopes = Suppressions(source, ["IDE0300"]);

        scopes.ShouldContainKey(("IDE0300", "field:Example._first"));
    }

    [Fact]
    public void SuppressionScopes_PragmaOverAMultilineField_AttributesTheRuleToTheField()
    {
        const string source = """
            public class Example
            {
            #pragma warning disable IDE0305
                private readonly Dictionary<string, int>
                    _values = [];
            #pragma warning restore IDE0305
            }
            """;

        var scopes = Suppressions(source, ["IDE0305"]);

        scopes.ShouldContainKey(("IDE0305", "field:Example._values"));
    }

    [Fact]
    public void SuppressionScopes_PragmaOverAPropertyWithAccessorBlock_IsNotReadAsAField()
    {
        const string source = """
            public class Example
            {
            #pragma warning disable IDE0078
                public int Value
                {
                    get;
                } = 1;
            #pragma warning restore IDE0078
            }
            """;

        var scopes = Suppressions(source, ["IDE0078"]);

        scopes.Keys.ShouldNotContain(key => key.Scope.StartsWith("field:", StringComparison.Ordinal));
    }

    [Fact]
    public void SuppressionScopes_PragmaOverAFieldWithAMultilineInitializer_RecordsOneField()
    {
        const string source = """
            public class Example
            {
            #pragma warning disable IDE0078
                private readonly bool _enabled =
                    Config.Mode == 1 || Config.Mode == 2;
            #pragma warning restore IDE0078
            }
            """;

        var scopes = Suppressions(source, ["IDE0078"]);

        scopes.Keys
            .Where(key => key.Scope.StartsWith("field:", StringComparison.Ordinal))
            .ShouldHaveSingleItem()
            .Scope.ShouldBe("field:Example._enabled");
    }

    [Fact]
    public void FindNewSuppressionsIn_MovingAFieldInitializerOntoItsOwnLine_Passes()
    {
        const string baseline = """
            public class Example
            {
            #pragma warning disable IDE0078
                private readonly bool _enabled = Config.Mode == 1 || Config.Mode == 2;
            #pragma warning restore IDE0078
            }
            """;
        const string current = """
            public class Example
            {
            #pragma warning disable IDE0078
                private readonly bool _enabled =
                    Config.Mode == 1 || Config.Mode == 2;
            #pragma warning restore IDE0078
            }
            """;

        FindSuppressionsIn("Example.cs", baseline, current).ShouldBeEmpty();
    }

    [Fact]
    public void FindNewSuppressionsIn_WideningPragmaOverASecondField_Fails()
    {
        const string baseline = """
            public class Example
            {
            #pragma warning disable IDE0300
                private readonly int[] _first = [1];
            #pragma warning restore IDE0300
            }
            """;
        const string current = """
            public class Example
            {
            #pragma warning disable IDE0300
                private readonly int[] _first = [1];
                private readonly int[] _second = [2];
            #pragma warning restore IDE0300
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("field:Example._second");
    }

    [Fact]
    public void FindNewSuppressionsIn_UnchangedPragmaOverFields_Passes()
    {
        const string source = """
            public class Example
            {
            #pragma warning disable IDE0300
                private readonly int[] _first = [1];
                private readonly int[] _second = [2];
            #pragma warning restore IDE0300
            }
            """;

        FindSuppressionsIn("Example.cs", source, source).ShouldBeEmpty();
    }

    [Fact]
    public void FindNewSuppressionsIn_MovedSuppression_FailsForTheNewMember()
    {
        const string baseline = """
            public class Example
            {
            #pragma warning disable S3776
                public void First() { }
            #pragma warning restore S3776
                public void Second() { }
            }
            """;
        const string current = """
            public class Example
            {
                public void First() { }
            #pragma warning disable S3776
                public void Second() { }
            #pragma warning restore S3776
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("member:Example.Second");
    }

    [Fact]
    public void FindNewSuppressionsIn_RemovedRestore_ThatWidensTheScope_FailsForTheNewMember()
    {
        const string baseline = """
            public class Example
            {
            #pragma warning disable S3776
                public void First() { }
            #pragma warning restore S3776
                public void Second() { }
            }
            """;
        const string current = """
            public class Example
            {
            #pragma warning disable S3776
                public void First() { }
                public void Second() { }
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("member:Example.Second");
    }

    [Fact]
    public void FindNewSuppressionsIn_ConditionalRestore_DoesNotNarrowTheSuppression_Fails()
    {
        const string baseline = """
            public class Example
            {
            #pragma warning disable S3776
                public void First() { }
            #pragma warning restore S3776
                public void Second() { }
            }
            """;
        const string current = """
            public class Example
            {
            #pragma warning disable S3776
                public void First() { }
            #if FEATURE
            #pragma warning restore S3776
            #endif
                public void Second() { }
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("member:Example.Second");
    }

    [Fact]
    public void FindNewSuppressionsIn_SecondSuppressionForAnAlreadySuppressedRule_Fails()
    {
        const string baseline = """
            public class Example
            {
            #pragma warning disable S3776
                public void First() { }
            #pragma warning restore S3776
                public void Second() { }
            }
            """;
        const string current = """
            public class Example
            {
            #pragma warning disable S3776
                public void First() { }
            #pragma warning restore S3776
            #pragma warning disable S3776
                public void Second() { }
            #pragma warning restore S3776
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("member:Example.Second");
    }

    [Fact]
    public void FindNewSuppressionsIn_UnchangedSuppressions_WithCommentEdits_Passes()
    {
        const string baseline = """
            public class Example
            {
            #pragma warning disable CA1506
                public void Run() { }
            #pragma warning restore CA1506
            }
            """;
        const string current = """
            // A new explanatory comment above the class.
            public class Example
            {
                // Comments inside the suppressed member are fine too.
            #pragma warning disable CA1506
                public void Run() { }
            #pragma warning restore CA1506
            }
            """;

        FindSuppressionsIn("Example.cs", baseline, current).ShouldBeEmpty();
    }

    [Fact]
    public void FindNewSuppressionsIn_NewFileWithASuppression_Fails()
    {
        const string current = """
            public class Example
            {
            #pragma warning disable CA1502
                public void Run() { }
            #pragma warning restore CA1502
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, current);

        failures.ShouldHaveSingleItem().ShouldContain("CA1502");
    }

    [Fact]
    public void SuppressionScopes_PragmaWithWhitespaceAfterHash_IsRecognized()
    {
        const string source = """
            public class Example
            {
            # pragma warning disable S3776
                public void Run() { }
            #  pragma warning restore S3776
            }
            """;

        var scopes = Suppressions(source);

        scopes.ShouldContainKey(("S3776", "member:Example.Run()"));
    }

    [Fact]
    public void FindNewSuppressionsIn_PragmaWithWhitespaceAfterHash_Fails()
    {
        const string baseline = """
            public class Example
            {
                public void Run() { }
            }
            """;
        const string current = """
            public class Example
            {
            # pragma warning disable S3776
                public void Run() { }
            # pragma warning restore S3776
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("S3776");
    }

    [Fact]
    public void SuppressionScopes_AttributeWithConcatenatedRuleArgument_IsResolvedToTheRuleId()
    {
        const string source = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA" + "1506:Avoid excessive class coupling")]
            public class Example
            {
            }
            """;

        var scopes = Suppressions(source);

        scopes.ShouldContainKey(("CA1506", "type:Example"));
    }

    [Fact]
    public void SuppressionScopes_AttributeWithEscapedRuleId_IsDetected()
    {
        const string source = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "\u0043A1506:Avoid excessive class coupling")]
            public class Example
            {
            }
            """;

        var scopes = Suppressions(source);

        scopes.ShouldContainKey(("CA1506", "type:Example"));
    }

    [Fact]
    public void FindNewSuppressionsIn_AttributeWithEscapedRuleId_Fails()
    {
        const string current = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "\u0043A1506:Avoid excessive class coupling")]
            public class Example
            {
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, current);

        failures.ShouldHaveSingleItem().ShouldContain("CA1506");
    }

    [Fact]
    public void FindNewSuppressionsIn_EditedConcatenatedRuleArgument_Fails()
    {
        const string baseline = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA" + "1822:Avoid unnecessary code")]
            public class Example
            {
            }
            """;
        const string current = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA" + "1506:Avoid excessive class coupling")]
            public class Example
            {
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("CA1506");
    }

    [Fact]
    public void FindNewSuppressionsIn_LiteralWhitespaceDifference_Fails()
    {
        const string baseline = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA" + "15 06:Avoid excessive class coupling")]
            public class Example
            {
            }
            """;
        const string current = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA" + "1506:Avoid excessive class coupling")]
            public class Example
            {
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("CA1506");
    }

    [Fact]
    public void FindNewSuppressionsIn_EditedReferencedConstant_Fails()
    {
        const string baseline = """
            public class Example
            {
                private const string RuleId = "CA1822:Avoid unnecessary code";

                [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", RuleId)]
                public void Run() { }
            }
            """;
        const string current = """
            public class Example
            {
                private const string RuleId = "CA1506:Avoid excessive class coupling";

                [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", RuleId)]
                public void Run() { }
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("CA1506");
    }

    [Fact]
    public void FindNewSuppressionsIn_EditedConstantWithConcatenatedInitializer_Fails()
    {
        const string baseline = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", RuleIds.Id)]
            public class Example
            {
            }

            internal static class RuleIds
            {
                public const string Id = "CA" + "1822:Avoid unnecessary code";
            }
            """;
        const string current = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", RuleIds.Id)]
            public class Example
            {
            }

            internal static class RuleIds
            {
                public const string Id = "CA" + "1506:Avoid excessive class coupling";
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("CA1506");
    }

    [Fact]
    public void FindNewSuppressionsIn_UnresolvableRuleArgument_Fails()
    {
        const string current = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", RuleIds.Id)]
            public class Example
            {
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, current);

        failures.ShouldHaveSingleItem().ShouldContain("cannot be resolved");
        failures[0].ShouldContain("Example.cs(1)");
        failures[0].ShouldContain("RuleIds.Id");
    }

    [Fact]
    public void SuppressionScopes_AttributeWithRawStringRuleId_IsDetected()
    {
        const string source = """"
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", """CA1506:Avoid excessive class coupling""")]
            public class Example
            {
            }
            """";

        var scopes = Suppressions(source);

        scopes.ShouldContainKey(("CA1506", "type:Example"));
    }

    [Fact]
    public void FindNewSuppressionsIn_AttributeWithRawStringRuleId_Fails()
    {
        const string current = """"
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", """CA1506:Avoid excessive class coupling""")]
            public class Example
            {
            }
            """";

        var failures = FindSuppressionsIn("Example.cs", null, current);

        failures.ShouldHaveSingleItem().ShouldContain("CA1506");
    }

    [Fact]
    public void FindNewSuppressionsIn_MultilineRawStringRuleArgument_Fails()
    {
        const string current = """"
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", """
                CA1506:Avoid excessive class coupling
                """)]
            public class Example
            {
            }
            """";

        var failures = FindSuppressionsIn("Example.cs", null, current);

        failures.ShouldHaveSingleItem().ShouldContain("cannot be resolved");
    }

    [Fact]
    public void FindNewSuppressionsIn_EditedQualifiedConstant_ResolvesTheQualifiedDeclaration()
    {
        const string baseline = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", RuleIds.Id)]
            public class Example
            {
            }

            internal static class OtherIds
            {
                public const string Id = "CA1822:Avoid unnecessary code";
            }

            internal static class RuleIds
            {
                public const string Id = "CA1822:Avoid unnecessary code";
            }
            """;
        const string current = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", RuleIds.Id)]
            public class Example
            {
            }

            internal static class OtherIds
            {
                public const string Id = "CA1822:Avoid unnecessary code";
            }

            internal static class RuleIds
            {
                public const string Id = "CA1506:Avoid excessive class coupling";
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("CA1506");
    }

    [Fact]
    public void FindNewSuppressionsIn_AmbiguousUnqualifiedConstant_Fails()
    {
        const string source = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", Id)]
            public class Example
            {
            }

            internal static class OtherIds
            {
                public const string Id = "CA1822:Avoid unnecessary code";
            }

            internal static class RuleIds
            {
                public const string Id = "CA1506:Avoid excessive class coupling";
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, source);

        failures.ShouldHaveSingleItem().ShouldContain("cannot be resolved");
    }

    [Fact]
    public void FindNewSuppressionsIn_ExternalQualifiedReference_DoesNotBindToALocalConstant()
    {
        const string baseline = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", ExternalIds.Id)]
            public class Example
            {
            }

            internal static class RuleIds
            {
                public const string Id = "CA1822:Avoid unnecessary code";
            }
            """;
        const string current = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", ExternalIds.Id)]
            public class Example
            {
            }

            internal static class RuleIds
            {
                public const string Id = "CA1822:Avoid unnecessary code";
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("cannot be resolved");
    }

    [Fact]
    public void FindNewSuppressionsIn_ExternalNamespaceTypeWithMatchingName_Fails()
    {
        const string source = """
            namespace Other
            {
                internal static class RuleIds
                {
                    public const string Id = "CA1822:Avoid unnecessary code";
                }
            }

            [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", External.RuleIds.Id)]
            public class Example
            {
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, source);

        failures.ShouldHaveSingleItem().ShouldContain("cannot be resolved");
    }

    [Fact]
    public void FindNewSuppressionsIn_LocalNamespaceConstant_Resolves()
    {
        const string baseline = """
            namespace Other
            {
                [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", RuleIds.Id)]
                public class Example
                {
                }

                internal static class RuleIds
                {
                    public const string Id = "CA1822:Avoid unnecessary code";
                }
            }
            """;
        const string current = """
            namespace Other
            {
                [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", RuleIds.Id)]
                public class Example
                {
                }

                internal static class RuleIds
                {
                    public const string Id = "CA1506:Avoid excessive class coupling";
                }
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("CA1506");
    }

    [Fact]
    public void FindNewSuppressionsIn_FullyQualifiedNamespaceConstant_Resolves()
    {
        const string baseline = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", Other.RuleIds.Id)]
            public class Example
            {
            }

            namespace Other
            {
                internal static class RuleIds
                {
                    public const string Id = "CA1822:Avoid unnecessary code";
                }
            }
            """;
        const string current = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", Other.RuleIds.Id)]
            public class Example
            {
            }

            namespace Other
            {
                internal static class RuleIds
                {
                    public const string Id = "CA1506:Avoid excessive class coupling";
                }
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("CA1506");
    }

    [Fact]
    public void FindNewSuppressionsIn_LocalConstantInsideMethod_IsNotAnAttributeCandidate()
    {
        const string source = """
            using static External.RuleIds;

            public class Example
            {
                public void Other()
                {
                    const string Id = "CA1822:Avoid unnecessary code";
                }

                [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", Id)]
                public void Run() { }
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, source);

        failures.ShouldHaveSingleItem().ShouldContain("cannot be resolved");
    }

    [Fact]
    public void FindNewSuppressionsIn_MovedSuppressionBetweenTypesWithTheSameMemberName_Fails()
    {
        const string baseline = """
            public class A
            {
            #pragma warning disable S3776
                public void Run() { }
            #pragma warning restore S3776
            }

            public class B
            {
                public void Run() { }
            }
            """;
        const string current = """
            public class A
            {
                public void Run() { }
            }

            public class B
            {
            #pragma warning disable S3776
                public void Run() { }
            #pragma warning restore S3776
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("member:B.Run");
    }

    [Fact]
    public void FindNewSuppressionsIn_MovedSuppressionBetweenOverloads_Fails()
    {
        const string baseline = """
            public class Example
            {
            #pragma warning disable S3776
                public void Run(int value) { }
            #pragma warning restore S3776

                public void Run(string value) { }
            }
            """;
        const string current = """
            public class Example
            {
                public void Run(int value) { }

            #pragma warning disable S3776
                public void Run(string value) { }
            #pragma warning restore S3776
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("member:Example.Run(stringvalue)");
    }

    [Fact]
    public void FindNewSuppressionsIn_MovedSuppressionBetweenMultilineOverloads_Fails()
    {
        const string baseline = """
            public class Example
            {
            #pragma warning disable S3776
                public void Run(
                    int value) { }
            #pragma warning restore S3776

                public void Run(
                    string value) { }
            }
            """;
        const string current = """
            public class Example
            {
                public void Run(
                    int value) { }

            #pragma warning disable S3776
                public void Run(
                    string value) { }
            #pragma warning restore S3776
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("member:Example.Run(stringvalue)");
    }

    [Fact]
    public void CanonicalizePath_EquivalentSpellings_ReturnTheRepositoryRelativePath()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "sharpgate-gate-root"));

        Program.CanonicalizePath(root, "src/Project/A.cs").ShouldBe("src/Project/A.cs");
        Program.CanonicalizePath(root, "./src/Project/A.cs").ShouldBe("src/Project/A.cs");
        Program.CanonicalizePath(root, Path.Combine(root, "src", "Project", "A.cs"))
            .ShouldBe("src/Project/A.cs");
    }

    [Fact]
    public void FindNewSuppressionsIn_MovedAssemblySuppressionTarget_Fails()
    {
        const string baseline = """
            [assembly: System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Scope = "member", Target = "~M:Example.First")]
            """;
        const string current = """
            [assembly: System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Scope = "member", Target = "~M:Example.Second")]
            """;

        var failures = FindSuppressionsIn("GlobalSuppressions.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("target:~M:Example.Second");
    }

    [Fact]
    public void FindNewSuppressionsIn_UnresolvableSuppressionTarget_Fails()
    {
        const string source = """
            [assembly: System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Scope = "member", Target = nameof(Example.First))]
            """;

        var failures = FindSuppressionsIn("GlobalSuppressions.cs", null, source);

        failures.ShouldHaveSingleItem().ShouldContain("cannot be resolved");
    }

    [Fact]
    public void FindNewSuppressionsIn_ChangedAssemblySuppressionScope_Fails()
    {
        const string baseline = """
            [assembly: System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Scope = "member", Target = "~M:Example.First")]
            """;
        const string current = """
            [assembly: System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Scope = "type", Target = "~M:Example.First")]
            """;

        var failures = FindSuppressionsIn("GlobalSuppressions.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("scope:type");
    }

    [Fact]
    public void FindNewSuppressionsIn_ChangedAssemblySuppressionUsageTarget_Fails()
    {
        const string baseline = """
            [assembly: System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Scope = "member", Target = "~M:Example.First")]
            """;
        const string current = """
            [module: System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Scope = "member", Target = "~M:Example.First")]
            """;

        var failures = FindSuppressionsIn("GlobalSuppressions.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("attribute:module");
    }

    [Fact]
    public void FindNewSuppressionsIn_ActivatedConditionalSuppression_Fails()
    {
        const string baseline = """
            public class Example
            {
            #if false
            #pragma warning disable S3776
                public void Run() { }
            #pragma warning restore S3776
            #endif
            }
            """;
        const string current = """
            public class Example
            {
            #if true
            #pragma warning disable S3776
                public void Run() { }
            #pragma warning restore S3776
            #endif
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("if:true:true");
    }

    [Fact]
    public void FindNewSuppressionsIn_ActivatedElseBranchSuppression_Fails()
    {
        const string baseline = """
            public class Example
            {
            #if true
            #else
            #pragma warning disable S3776
            #endif
                public void Run() { }
            #pragma warning restore S3776
            }
            """;
        const string current = """
            public class Example
            {
            #if false
            #else
            #pragma warning disable S3776
            #endif
                public void Run() { }
            #pragma warning restore S3776
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("if:false:false/else:true");
    }

    [Fact]
    public void FindNewSuppressionsIn_ActivatedElifBranchSuppression_Fails()
    {
        const string baseline = """
            public class Example
            {
            #if true
            #elif true
            #pragma warning disable S3776
            #endif
                public void Run() { }
            #pragma warning restore S3776
            }
            """;
        const string current = """
            public class Example
            {
            #if false
            #elif true
            #pragma warning disable S3776
            #endif
                public void Run() { }
            #pragma warning restore S3776
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("if:false:false/elif:true:true");
    }

    [Fact]
    public void FindNewSuppressionsIn_SymbolDefinedInMaybeActiveBranch_KeepsSuppressionActive()
    {
        const string source = """
            #if SWITCH
            #define HIDE
            #endif

            public class Example
            {
            #if !HIDE
            #pragma warning disable S3776
                public void Run() { }
            #pragma warning restore S3776
            #endif
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, source);

        failures.ShouldHaveSingleItem().ShouldContain("S3776");
    }

    [Fact]
    public void FindNewSuppressionsIn_SymbolDefinedInElifAfterUnknownBranch_StaysUncertain()
    {
        const string source = """
            #if SWITCH
            #elif true
            #define HIDE
            #endif

            public class Example
            {
            #if !HIDE
            #pragma warning disable S3776
                public void Run() { }
            #pragma warning restore S3776
            #endif
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, source);

        failures.ShouldHaveSingleItem().ShouldContain("S3776");
    }

    [Fact]
    public void FindNewSuppressionsIn_SymbolDefinedUnconditionally_HidesTheSuppressedBranch()
    {
        const string source = """
            #define HIDE

            public class Example
            {
            #if !HIDE
            #pragma warning disable S3776
                public void Run() { }
            #pragma warning restore S3776
            #endif
            }
            """;

        FindSuppressionsIn("Example.cs", null, source).ShouldBeEmpty();
    }

    [Fact]
    public void FindNewSuppressionsIn_SymbolDefinitionThatActivatesSuppression_Fails()
    {
        const string baseline = """
            public class Example
            {
            #if FEATURE
            #pragma warning disable S3776
                public void Run() { }
            #pragma warning restore S3776
            #endif
            }
            """;
        const string current = """
            #define FEATURE

            public class Example
            {
            #if FEATURE
            #pragma warning disable S3776
                public void Run() { }
            #pragma warning restore S3776
            #endif
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("if:FEATURE:true");
    }

    [Fact]
    public void FindNewSuppressionsIn_SuppressionInInactiveSymbolBranch_IsNotRecorded()
    {
        const string source = """
            #undef FEATURE

            public class Example
            {
            #if FEATURE
            #pragma warning disable S3776
                public void Run() { }
            #pragma warning restore S3776
            #endif
            }
            """;

        FindSuppressionsIn("Example.cs", null, source).ShouldBeEmpty();
    }

    [Fact]
    public void FindNewSuppressionsIn_UnchangedConditionalSuppression_Passes()
    {
        const string source = """
            public class Example
            {
            #if DEBUG
            #pragma warning disable S3776
                public void Run() { }
            #pragma warning restore S3776
            #endif
            }
            """;

        FindSuppressionsIn("Example.cs", source, source).ShouldBeEmpty();
    }

    [Fact]
    public void FindNewSuppressionsIn_AliasedSuppressMessageAttribute_Fails()
    {
        const string source = """
            using Hidden = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;

            public class Example
            {
                [Hidden("Maintainability", "CA1506:Avoid excessive class coupling")]
                public void Run() { }
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, source);

        failures.ShouldHaveSingleItem().ShouldContain("CA1506");
    }

    [Fact]
    public void FindNewSuppressionsIn_GlobalAliasFromAnotherFile_Fails()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "Aliases.cs",
            "global using Hidden = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;");
        const string source = """
            public class Example
            {
                [Hidden("Maintainability", "CA1506:Avoid excessive class coupling")]
                public void Run() { }
            }
            """;
        workspace.WriteFile("Example.cs", source);

        var aliases = Program.FindProjectGlobalAliases(workspace.Root, "Example.csproj");

        aliases.ShouldContain("Hidden");
        FindSuppressionsIn("Example.cs", null, source, aliases)
            .ShouldHaveSingleItem().ShouldContain("CA1506");
    }

    [Fact]
    public void FindNewSuppressionsIn_AliasBecomingSuppressMessage_Fails()
    {
        const string baseline = """
            public class Example
            {
                [Hidden("Maintainability", "CA1506:Avoid excessive class coupling")]
                public void Run() { }
            }
            """;
        const string current = """
            public class Example
            {
                // comment edit only
                [Hidden("Maintainability", "CA1506:Avoid excessive class coupling")]
                public void Run() { }
            }
            """;

        var failures = FindSuppressionsIn(
            "Example.cs",
            baseline,
            current,
            projectAliases: ["Hidden"],
            baselineProjectAliases: []);

        failures.ShouldHaveSingleItem().ShouldContain("CA1506");
    }

    [Fact]
    public void FindNewSuppressionsIn_UnchangedAliasWithCommentEdit_Passes()
    {
        const string baseline = """
            public class Example
            {
                [Hidden("Maintainability", "CA1506:Avoid excessive class coupling")]
                public void Run() { }
            }
            """;
        const string current = """
            public class Example
            {
                // comment edit only
                [Hidden("Maintainability", "CA1506:Avoid excessive class coupling")]
                public void Run() { }
            }
            """;

        FindSuppressionsIn(
                "Example.cs",
                baseline,
                current,
                projectAliases: ["Hidden"],
                baselineProjectAliases: ["Hidden"])
            .ShouldBeEmpty();
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void FindNewSuppressionsIn_NewSuppression_ReportsTheDeclarationLine(string newLine)
    {
        var current = string.Join(
            newLine,
            "// leading comment",
            "[System.Diagnostics.CodeAnalysis.SuppressMessage(\"Design\", \"CA1506:Avoid excessive class coupling\")]",
            "public class Example",
            "{",
            "}");

        var failures = FindSuppressionsIn("Example.cs", null, current);

        failures.ShouldHaveSingleItem().ShouldContain("Example.cs(3)");
    }

    [Fact]
    public void FindNewSuppressionsIn_AttributeWithConstantRuleArgument_Fails()
    {
        const string current = """
            public class Example
            {
                private const string RuleId = "CA1506:Avoid excessive class coupling";

                [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", RuleId)]
                public void Run() { }
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, current);

        failures.ShouldHaveSingleItem().ShouldContain("CA1506");
    }

    [Fact]
    public void FindNewSuppressionsIn_UnqualifiedReferenceToAnotherType_Fails()
    {
        const string source = """
            using static External.RuleIds;

            namespace Local;

            internal static class OtherIds
            {
                public const string Id = "CA1822:Avoid unnecessary code";
            }

            [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", Id)]
            internal class Example { }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, source);

        failures.ShouldHaveSingleItem().ShouldContain("cannot be resolved");
    }

    [Fact]
    public void FindNewSuppressionsIn_UnchangedNonLiteralAttribute_Passes()
    {
        const string source = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA" + "1506:Avoid excessive class coupling")]
            public class Example
            {
            }
            """;

        FindSuppressionsIn("Example.cs", source, source).ShouldBeEmpty();
    }

    [Fact]
    public void FindBaselineProjectGlobalAliases_ReadsTheBaseRevision()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/Project/Aliases.cs",
            "global using Hidden = Custom.NoOpAttribute;");
        workspace.WriteFile("src/Project/Project.csproj", "<Project />");
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        workspace.WriteFile(
            "src/Project/Aliases.cs",
            "global using Hidden = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;");

        Program.FindBaselineProjectGlobalAliases(workspace.Root, "HEAD", "src/Project/Project.csproj")
            .ShouldBeEmpty();
        Program.FindProjectGlobalAliases(workspace.Root, "src/Project/Project.csproj")
            .ShouldContain("Hidden");
    }

    [Fact]
    public void FindBaselineProjectGlobalAliases_ReadsRootProjectAliasesFromBaseRevision()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "Aliases.cs",
            "global using Hidden = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;");
        workspace.WriteFile("App.csproj", "<Project />");
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        workspace.WriteFile("Aliases.cs", "global using Hidden = Custom.NoOpAttribute;");

        Program.FindBaselineProjectGlobalAliases(workspace.Root, "HEAD", "App.csproj")
            .ShouldContain("Hidden");
        Program.FindProjectGlobalAliases(workspace.Root, "App.csproj").ShouldBeEmpty();
    }

    [Fact]
    public void FindBaselineProjectGlobalAliases_IgnoresGeneratedFolders()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "obj/LegacyAliases.cs",
            "global using Hidden = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;");
        workspace.WriteFile("Aliases.cs", "global using Hidden = Custom.NoOpAttribute;");
        workspace.WriteFile("App.csproj", "<Project />");
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.RunGit(workspace.Root, "add", "--force", "--all");
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        Program.FindBaselineProjectGlobalAliases(workspace.Root, "HEAD", "App.csproj")
            .ShouldBeEmpty();
        Program.FindProjectGlobalAliases(workspace.Root, "App.csproj").ShouldBeEmpty();
    }

    [Fact]
    public void FindBaselineProjectGlobalAliases_ReadsAliasSplitAcrossLines()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/Project/Aliases.cs",
            """
            global
            using Hidden = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;
            """);
        workspace.WriteFile("src/Project/Project.csproj", "<Project />");
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        Program.FindBaselineProjectGlobalAliases(workspace.Root, "HEAD", "src/Project/Project.csproj")
            .ShouldContain("Hidden");
    }

    [Fact]
    public void MaskLiteralsAndComments_PreservesLineBreaks()
    {
        const string source = """
            var open = "/*";
            var close = "*/";
            // trailing comment
            var value = 1;
            """;

        var masked = Program.MaskLiteralsAndComments(source);

        masked.Count(character => character == '\n').ShouldBe(source.Count(character => character == '\n'));
        masked.ShouldNotContain("/*");
        masked.ShouldNotContain("*/");
        masked.ShouldNotContain("trailing comment");
        masked.ShouldContain("var value = 1;");
    }

    [Fact]
    public void SuppressionScopes_WildcardDisableThenTargetedRestore_ClosesOnlyThatRule()
    {
        const string source = """
            public class Example
            {
            #pragma warning disable
                public void First() { }
            #pragma warning restore CA1502
                public void Second() { }
            #pragma warning restore
            }
            """;

        var scopes = Suppressions(source);

        // The targeted restore closes CA1502; the bare disable still covers the other rules until
        // the bare restore.
        scopes.ShouldContainKey(("CA1502", "member:Example.First()"));
        scopes.ShouldNotContainKey(("CA1502", "member:Example.Second()"));
        scopes.ShouldContainKey(("CA1506", "member:Example.Second()"));
    }

    [Fact]
    public void SuppressionScopes_BareRestore_ClosesEveryNestedDisableForEachRule()
    {
        const string source = """
            public class Example
            {
            #pragma warning disable
                public void First() { }
            #pragma warning disable CA1502
                public void Second() { }
            #pragma warning restore
                public void Third() { }
            }
            """;

        var scopes = Suppressions(source);

        scopes.ShouldContainKey(("CA1502", "member:Example.First()"));
        scopes.ShouldContainKey(("CA1502", "member:Example.Second()"));
        scopes.ShouldNotContainKey(("CA1502", "member:Example.Third()"));
        scopes.ShouldNotContainKey(("CA1506", "member:Example.Third()"));
    }

    [Fact]
    public void SuppressionScopes_TargetedRestore_ClosesEveryNestedDisableForThatRule()
    {
        const string source = """
            public class Example
            {
            #pragma warning disable CA1506
                public void First() { }
            #pragma warning disable CA1506
                public void Second() { }
            #pragma warning restore CA1506
                public void Third() { }
            }
            """;

        var scopes = Suppressions(source);

        scopes.ShouldContainKey(("CA1506", "member:Example.First()"));
        scopes.ShouldContainKey(("CA1506", "member:Example.Second()"));
        scopes.ShouldNotContainKey(("CA1506", "member:Example.Third()"));
    }

    [Fact]
    public void SuppressionScopes_StyleOnlyRuleSet_DoesNotExpandWildcardToAnalyzerRules()
    {
        const string source = """
            public class Example
            {
            #pragma warning disable
                public void First() { }
            #pragma warning restore CA1502
                public void Second() { }
            #pragma warning restore
            }
            """;

        var scopes = Suppressions(source, ["IDE0005"]);

        scopes.ShouldContainKey(("IDE0005", "member:Example.Second()"));
        scopes.ShouldNotContainKey(("CA1502", "member:Example.First()"));
    }

    [Fact]
    public void MaskLiteralsAndComments_InterpolatedStringWithConditionalInnerStrings_HidesTheHole()
    {
        const string source = """
            var text = $"{(flag ? "yes" : "no")}";
            var value = 1;
            """;

        var masked = Program.MaskLiteralsAndComments(source);

        masked.ShouldNotContain("yes");
        masked.ShouldNotContain("no");
        masked.ShouldNotContain("flag");
        masked.ShouldContain("var value = 1;");
    }

    [Fact]
    public void MaskLiteralsAndComments_ParenthesizedTernaryWithBraceInFalseBranch_HidesTheHole()
    {
        const string source = """
            var text = $"{(flag ? "yes" : "}no")}";
            var value = 1;
            """;

        var masked = Program.MaskLiteralsAndComments(source);

        masked.ShouldNotContain("yes");
        masked.ShouldNotContain("}no");
        masked.ShouldNotContain("flag");
        masked.ShouldContain("var value = 1;");
    }

    [Theory]
    [InlineData("$@")]
    [InlineData("@$")]
    public void MaskLiteralsAndComments_VerbatimInterpolatedString_HidesTheHole(string prefix)
    {
        var source = $$"""
            var text = {{prefix}}"{(flag ? "yes" : "no")}";
            var value = 1;
            """;

        var masked = Program.MaskLiteralsAndComments(source);

        masked.ShouldNotContain("yes");
        masked.ShouldNotContain("no");
        masked.ShouldContain("var value = 1;");
    }

    [Fact]
    public void MaskLiteralsAndComments_NestedInterpolationWithCommentsAndFormat_StaysMasked()
    {
        const string source = """
            var a = $"{(flag ? $"inner-{value}" : "none")}";
            var b = $"{value /* comment */,5:N2}";
            var c = $"{{literal}}";
            var value = 1;
            """;

        var masked = Program.MaskLiteralsAndComments(source);

        masked.ShouldNotContain("inner-");
        masked.ShouldNotContain("none");
        masked.ShouldNotContain("comment");
        masked.ShouldNotContain("literal");
        masked.ShouldContain("var value = 1;");
    }

    [Fact]
    public void FindNewSuppressionsIn_SuppressionAfterInterpolatedString_IsDetected()
    {
        const string current = """
            public class Example
            {
                public string Text => $"{(flag ? "yes" : "no")}";

            #pragma warning disable CA1502
                public void Run() { }
            #pragma warning restore CA1502
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, current);

        failures.ShouldHaveSingleItem().ShouldContain("CA1502");
        failures[0].ShouldContain("member:Example.Run()");
    }

    [Fact]
    public void FindNewSuppressionsIn_SuppressionAfterInterpolatedStringWithBraceInBranch_IsDetected()
    {
        const string current = """
            public class Example
            {
                public string Text => $"{(flag ? "yes" : "}no")}";

            #pragma warning disable CA1502
                public void Run() { }
            #pragma warning restore CA1502
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, current);

        failures.ShouldHaveSingleItem().ShouldContain("CA1502");
        failures[0].ShouldContain("member:Example.Run()");
    }

    [Fact]
    public void FindNewSuppressionsIn_EightDigitUnicodeEscapeOutOfRange_FailsWithoutThrowing()
    {
        const string current = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "\UFFFFFFFF")]
            public class Example
            {
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, current);

        failures.ShouldHaveSingleItem().ShouldContain("cannot be resolved");
    }

    [Fact]
    public void SuppressionScopes_AttributeWithEightDigitUnicodeEscape_IsDetected()
    {
        const string source = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "\U00000043A1506:Avoid excessive class coupling")]
            public class Example
            {
            }
            """;

        var scopes = Suppressions(source);

        scopes.ShouldContainKey(("CA1506", "type:Example"));
    }

    [Fact]
    public void SuppressionScopes_PragmaInsideMethod_IsAttributedToTheEnclosingDeclaration()
    {
        const string source = """
            public class Example
            {
                public void Run()
                {
            #pragma warning disable S3776
                    if (true) { }
            #pragma warning restore S3776
                }
            }
            """;

        var scopes = Suppressions(source);

        scopes.ShouldContainKey(("S3776", "member:Example.Run()"));
    }

    [Fact]
    public void FindNewSuppressionsIn_MovedSuppressionBetweenNamespaces_Fails()
    {
        const string baseline = """
            namespace A
            {
                public class Example
                {
            #pragma warning disable S3776
                    public void Run() { }
            #pragma warning restore S3776
                }
            }

            namespace B
            {
                public class Example
                {
                    public void Run() { }
                }
            }
            """;
        const string current = """
            namespace A
            {
                public class Example
                {
                    public void Run() { }
                }
            }

            namespace B
            {
                public class Example
                {
            #pragma warning disable S3776
                    public void Run() { }
            #pragma warning restore S3776
                }
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", baseline, current);

        failures.ShouldHaveSingleItem().ShouldContain("member:B.Example.Run()");
    }

    [Fact]
    public void FindNewSuppressionsIn_ConfiguredCustomRuleAttribute_Fails()
    {
        const string current = """
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "SA1600:Elements should be documented")]
            public class Example
            {
            }
            """;

        var failures = FindSuppressionsIn(
            "Example.cs",
            null,
            current,
            gatedRules: ["SA1600"]);

        failures.ShouldHaveSingleItem().ShouldContain("SA1600");
    }

    [Fact]
    public void FindNewSuppressionsIn_Ag0001Suppression_Fails()
    {
        const string current = """
            public record Example
            {
            #pragma warning disable AG0001
                public List<int> Items { get; init; } = [];
            #pragma warning restore AG0001
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, current);

        failures.ShouldHaveSingleItem().ShouldContain("AG0001");
    }

    [Fact]
    public void FindNewSuppressionsIn_NamespaceCommentTrivia_KeepsTheSameScope()
    {
        const string baseline = """
            namespace A.B
            {
                public class Example
                {
                #pragma warning disable S3776
                    public void Run() { }
                #pragma warning restore S3776
                }
            }
            """;
        const string current = """
            namespace A/*comment*/.B
            {
                public class Example
                {
                #pragma warning disable S3776
                    public void Run() { }
                #pragma warning restore S3776
                }
            }
            """;

        FindSuppressionsIn("Example.cs", baseline, current).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("public Example() { }", "member:Example.Example()")]
    [InlineData("~Example() { }", "member:Example.~Example")]
    [InlineData(
        "public static Example operator +(Example left, Example right) => left;",
        "member:Example.operator+(Exampleleft,Exampleright)")]
    [InlineData(
        "public static implicit operator int(Example value) => 0;",
        "member:Example.operatorint(Examplevalue)")]
    [InlineData(
        "public event System.EventHandler Changed { add { } remove { } }",
        "member:Example.Changed")]
    [InlineData(
        "public int this[int index] { get => 0; set { } }",
        "member:Example.this[intindex]")]
    public void SuppressionScopes_AttributeOnSpecialMember_AttributesToThatMember(
        string declaration,
        string expectedScope)
    {
        var source = SpecialMemberSource(declaration, pragma: false);

        var scopes = Suppressions(source);

        scopes.ShouldContainKey(("CA1506", expectedScope));
    }

    [Theory]
    [InlineData("public Example() { }", "member:Example.Example()")]
    [InlineData("~Example() { }", "member:Example.~Example")]
    [InlineData(
        "public static Example operator +(Example left, Example right) => left;",
        "member:Example.operator+(Exampleleft,Exampleright)")]
    [InlineData(
        "public static implicit operator int(Example value) => 0;",
        "member:Example.operatorint(Examplevalue)")]
    [InlineData(
        "public event System.EventHandler Changed { add { } remove { } }",
        "member:Example.Changed")]
    [InlineData(
        "public int this[int index] { get => 0; set { } }",
        "member:Example.this[intindex]")]
    public void FindNewSuppressionsIn_PragmaOverSpecialMember_ReportsThatScope(
        string declaration,
        string expectedScope)
    {
        var source = SpecialMemberSource(declaration, pragma: true);

        var failures = FindSuppressionsIn("Example.cs", string.Empty, source);

        failures.ShouldHaveSingleItem().ShouldContain($"covering {expectedScope}");
    }

    [Fact]
    public void SuppressionScopes_NamedCheckIdAndCategoryArguments_ResolvesRuleId()
    {
        const string source = """
            public class Example
            {
                [System.Diagnostics.CodeAnalysis.SuppressMessage(
                    category: "Design",
                    checkId: "CA1506:Avoid excessive class coupling")]
                public void Run() { }
            }
            """;

        var scopes = Suppressions(source);

        scopes.ShouldContainKey(("CA1506", "member:Example.Run()"));
    }

    [Fact]
    public void FindNewSuppressionsIn_FileLevelPragmaWithNoDeclaration_ReportsUnscopedSuppression()
    {
        const string current = "#pragma warning disable CA1506\n";

        var failures = FindSuppressionsIn("Example.cs", string.Empty, current);

        failures.ShouldHaveSingleItem().ShouldContain("covering <none>");
    }

    [Fact]
    public void FindProjectGlobalAliases_ChainedAlias_ResolvesOnlyDirectSuppressMessageAlias()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "Aliases.cs",
            """
            global using Target = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;
            global using Chained = Target;
            """);
        workspace.WriteFile("App.csproj", "<Project />");

        Program.FindProjectGlobalAliases(workspace.Root, "App.csproj")
            .ShouldBe(["Target"]);
    }

    [Fact]
    public void FindProjectGlobalAliases_GlobalQualifiedNameWithConflictingType_RecognizesAliasByFullName()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "Aliases.cs",
            """
            global using Hidden = global::System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;
            namespace System.Diagnostics
            {
                public class CodeAnalysis
                {
                    public class SuppressMessageAttribute { }
                }
            }
            """);
        workspace.WriteFile("App.csproj", "<Project />");

        Program.FindProjectGlobalAliases(workspace.Root, "App.csproj").ShouldContain("Hidden");
    }

    [Fact]
    public void FindNewSuppressionsIn_AliasedAttributeWithExtraPositionalArgument_StillDetectsSuppression()
    {
        const string source = """
            using Hidden = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;
            public class Example
            {
                [Hidden("Design", "CA1506:Avoid excessive class coupling", "extra")]
                public void Run() { }
            }
            """;

        var failures = FindSuppressionsIn("Example.cs", null, source);

        failures.ShouldHaveSingleItem().ShouldContain("member:Example.Run()");
    }

    private static string SpecialMemberSource(string declaration, bool pragma)
    {
        var suppression = pragma
            ? "#pragma warning disable CA1506"
            : "[System.Diagnostics.CodeAnalysis.SuppressMessage(\"Design\", \"CA1506:Avoid excessive class coupling\")]";
        var restore = pragma ? "\n#pragma warning restore CA1506" : string.Empty;
        return $"using System;\npublic class Example\n{{\n{suppression}\n{declaration}{restore}\n}}\n";
    }
}
