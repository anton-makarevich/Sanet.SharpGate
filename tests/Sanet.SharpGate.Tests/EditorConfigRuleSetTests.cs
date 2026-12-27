using Shouldly;

namespace Sanet.SharpGate.Tests;

public class EditorConfigRuleSetTests
{
    [Fact]
    public void Parse_ClassifiesIdeRulesAsStyleAndOtherRulesAsAnalyzer()
    {
        const string editorConfig = """
            root = true

            [*.cs]
            dotnet_diagnostic.IDE0005.severity = warning
            dotnet_diagnostic.IDE0160.severity = none
            dotnet_diagnostic.IDE0161.severity = warning
            dotnet_diagnostic.CA1501.severity = warning
            dotnet_diagnostic.CA1859.severity = error
            dotnet_diagnostic.S3776.severity = warning
            dotnet_diagnostic.CA9999.severity = suggestion
            """;

        var rules = EditorConfigRuleSet.Parse(editorConfig);

        rules.StyleRules.ShouldBe(["IDE0005", "IDE0161"]);
        rules.AnalyzerRules.ShouldBe(["AG0001", "CA1501", "CA1859", "S3776"]);
        rules.GatedRules.ShouldBe(["AG0001", "CA1501", "CA1859", "IDE0005", "IDE0161", "S3776"]);
        rules.StyleOnlyGatedRules.ShouldBe(["AG0001", "IDE0005", "IDE0161"]);
    }

    [Fact]
    public void Parse_DiscoversPathScopedCaRulesAcrossMultipleCsharpSections()
    {
        const string editorConfig = """
            root = true

            [*.cs]
            dotnet_diagnostic.CA1501.severity = warning
            dotnet_diagnostic.IDE0005.severity = warning

            [src/App.Core/**/*.cs]
            dotnet_diagnostic.CA1001.severity = warning
            dotnet_diagnostic.CA1305.severity = none

            [src/App.Presentation/**/*.cs]
            dotnet_diagnostic.CA1848.severity = warning
            dotnet_diagnostic.IDE0078.severity = error
            """;

        var rules = EditorConfigRuleSet.Parse(editorConfig);

        rules.AnalyzerRules.ShouldBe(["AG0001", "CA1001", "CA1501", "CA1848"]);
        rules.StyleRules.ShouldBe(["IDE0005", "IDE0078"]);
    }

    [Fact]
    public void Parse_IgnoresNonCsharpSectionsAndNonGatingSeverities()
    {
        const string editorConfig = """
            root = true

            [*.json]
            dotnet_diagnostic.CA1001.severity = warning

            [*.cs]
            dotnet_diagnostic.CA1501.severity = none
            dotnet_diagnostic.CA1502.severity = silent
            dotnet_diagnostic.CA1505.severity = suggestion
            dotnet_diagnostic.CA1506.severity = hidden
            """;

        var rules = EditorConfigRuleSet.Parse(editorConfig);

        rules.StyleRules.ShouldBeEmpty();
        rules.AnalyzerRules.ShouldBe(["AG0001"]);
        rules.GatedRules.ShouldBe(["AG0001"]);
    }

    [Fact]
    public void Parse_HandlesBraceExtensionListsForCsharpFiles()
    {
        const string editorConfig = """
            root = true

            [*.{cs,vb}]
            dotnet_diagnostic.CA1506.severity = warning
            dotnet_diagnostic.IDE0005.severity = warning
            """;

        var rules = EditorConfigRuleSet.Parse(editorConfig);

        rules.AnalyzerRules.ShouldContain("CA1506");
        rules.StyleRules.ShouldContain("IDE0005");
    }

    [Fact]
    public void Parse_RecognizesGeneralSectionsThatApplyToCsharpFiles()
    {
        const string editorConfig = """
            root = true

            [*]
            dotnet_diagnostic.IDE0005.severity = warning

            [src/**]
            dotnet_diagnostic.CA1506.severity = warning

            [*.json]
            dotnet_diagnostic.CA1001.severity = warning
            """;

        var rules = EditorConfigRuleSet.Parse(editorConfig);

        rules.StyleRules.ShouldBe(["IDE0005"]);
        rules.AnalyzerRules.ShouldBe(["AG0001", "CA1506"]);
    }

    [Fact]
    public void Parse_RecognizesFilenameSpecificCsharpSections()
    {
        const string editorConfig = """
            root = true

            [*.Tests.cs]
            dotnet_diagnostic.IDE0005.severity = warning

            [*.generated.cs]
            dotnet_diagnostic.CA1506.severity = warning
            """;

        var rules = EditorConfigRuleSet.Parse(editorConfig);

        rules.StyleRules.ShouldBe(["IDE0005"]);
        rules.AnalyzerRules.ShouldBe(["AG0001", "CA1506"]);
    }

    [Fact]
    public void Parse_RecognizesWildcardAlternativesAndRootAnchoredCsharpSections()
    {
        const string editorConfig = """
            root = true

            [*.?s]
            dotnet_diagnostic.IDE0005.severity = warning

            [*.[ac]s]
            dotnet_diagnostic.CA1506.severity = warning

            [/src/App/File.cs]
            dotnet_diagnostic.CA1001.severity = warning

            [*.css]
            dotnet_diagnostic.CA2000.severity = warning
            """;

        var rules = EditorConfigRuleSet.Parse(editorConfig);

        rules.StyleRules.ShouldBe(["IDE0005"]);
        rules.AnalyzerRules.ShouldBe(["AG0001", "CA1001", "CA1506"]);
    }

    [Fact]
    public void TryLoad_ExcessiveBraceExpansion_FailsClearly()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            ".editorconfig",
            $"root = true\n\n[{string.Concat(Enumerable.Repeat("{a,b}", 12))}.cs]\n"
            + "dotnet_diagnostic.IDE0005.severity = warning\n");

        var loaded = EditorConfigRuleSet.TryLoad(workspace.Root, out var rules, out var error);

        loaded.ShouldBeFalse();
        rules.ShouldBeNull();
        error.ShouldNotBeNull().ShouldContain("brace expansion exceeds the limit");
    }

    [Fact]
    public void TryLoad_ExcessiveBraceExpansionInUnrelatedSection_IsIgnored()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            ".editorconfig",
            $"root = true\n\n[{string.Concat(Enumerable.Repeat("{a,b}", 12))}.txt]\n"
            + "dotnet_diagnostic.IDE0005.severity = warning\n");

        var loaded = EditorConfigRuleSet.TryLoad(workspace.Root, out var rules, out var error);

        loaded.ShouldBeTrue(error);
        rules.ShouldNotBeNull();
        rules.GatedRules.ShouldBe(["AG0001"]);
    }

    [Fact]
    public void Parse_AlwaysIncludesCustomRecordEqualityRule()
    {
        var rules = EditorConfigRuleSet.Parse("root = true\n");

        rules.AnalyzerRules.ShouldBe(["AG0001"]);
        rules.GatedRules.ShouldBe(["AG0001"]);
        rules.StyleOnlyGatedRules.ShouldBe(["AG0001"]);
    }

    [Fact]
    public void TryLoad_MissingEditorConfig_FailsClearly()
    {
        using var workspace = new TempDirectory();

        var loaded = EditorConfigRuleSet.TryLoad(workspace.Root, out var rules, out var error);

        loaded.ShouldBeFalse();
        rules.ShouldBeNull();
        error.ShouldNotBeNull().ShouldContain(".editorconfig");
    }

    [Fact]
    public void TryLoad_ReadsRepositoryRootEditorConfig()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            ".editorconfig",
            """
            root = true

            [*.cs]
            dotnet_diagnostic.CA1506.severity = warning
            dotnet_diagnostic.IDE0005.severity = warning
            """);

        var loaded = EditorConfigRuleSet.TryLoad(workspace.Root, out var rules, out var error);

        loaded.ShouldBeTrue(error);
        rules.ShouldNotBeNull();
        rules.GatedRules.ShouldContain("CA1506");
        rules.GatedRules.ShouldContain("IDE0005");
        rules.GatedRules.ShouldContain("AG0001");
    }
}
