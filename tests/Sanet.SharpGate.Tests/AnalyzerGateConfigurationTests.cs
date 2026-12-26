using System.Text.Json;
using Shouldly;

namespace Sanet.SharpGate.Tests;

public class AnalyzerGateConfigurationTests
{
    private const string ValidConfig = """
        {
          "analyzedProjectPrefixes": [
            "src/App/"
          ],
          "styleOnlyProjectPrefixes": [
            "src/App.Desktop/",
            "tests/App.Test/"
          ],
          "platformHeadPrefixes": [
            "src/App.Android/",
            "src/App.Browser/",
            "src/App.iOS/"
          ],
          "codeMetricsConfigPath": "CodeMetricsConfig.txt",
          "codeMetricsConfigValidationProject": "src/App/App.csproj",
          "exclusionsFile": "tools/analyzer-gate/exclusions.txt"
        }
        """;

    [Fact]
    public void TryLoad_LoadsAllConfigurableValues()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile("tools/analyzer-gate/config.json", ValidConfig);

        var loaded = AnalyzerGateConfiguration.TryLoad(workspace.Root, null, out var config, out var error);

        loaded.ShouldBeTrue(error);
        config.ShouldNotBeNull();
        config.AnalyzedProjectPrefixes.ShouldBe(["src/App/"]);
        config.StyleOnlyProjectPrefixes.ShouldBe(["src/App.Desktop/", "tests/App.Test/"]);
        config.PlatformHeadPrefixes.ShouldBe(["src/App.Android/", "src/App.Browser/", "src/App.iOS/"]);
        config.CodeMetricsConfigPath.ShouldBe("CodeMetricsConfig.txt");
        config.CodeMetricsConfigValidationProject.ShouldBe("src/App/App.csproj");
        config.ExclusionsFile.ShouldBe("tools/analyzer-gate/exclusions.txt");
    }

    [Fact]
    public void TryLoad_ExplicitConfigPathOverridesDefaultPath()
    {
        using var workspace = new TempDirectory();
        var path = workspace.WriteFile("custom/config.json", ValidConfig);

        var loaded = AnalyzerGateConfiguration.TryLoad(workspace.Root, path, out var config, out var error);

        loaded.ShouldBeTrue(error);
        config.ShouldNotBeNull();
        config.ExclusionsFile.ShouldBe("tools/analyzer-gate/exclusions.txt");
    }

    [Fact]
    public void TryLoad_MissingConfig_FailsClearly()
    {
        using var workspace = new TempDirectory();

        var loaded = AnalyzerGateConfiguration.TryLoad(workspace.Root, null, out var config, out var error);

        loaded.ShouldBeFalse();
        config.ShouldBeNull();
        error.ShouldNotBeNull().ShouldContain("configuration file not found");
    }

    [Fact]
    public void TryLoad_MalformedJson_FailsClearly()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile("tools/analyzer-gate/config.json", "{ not json");

        var loaded = AnalyzerGateConfiguration.TryLoad(workspace.Root, null, out var config, out var error);

        loaded.ShouldBeFalse();
        config.ShouldBeNull();
        error.ShouldNotBeNull().ShouldContain("not valid JSON");
    }

    [Fact]
    public void TryLoad_EmptyAnalyzedProjectPrefixes_FailsClearly()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "tools/analyzer-gate/config.json",
            ValidConfig.Replace("\"src/App/\"", string.Empty, StringComparison.Ordinal));

        var loaded = AnalyzerGateConfiguration.TryLoad(workspace.Root, null, out _, out var error);

        loaded.ShouldBeFalse();
        error.ShouldNotBeNull().ShouldContain("analyzedProjectPrefixes");
    }

    [Fact]
    public void TryLoad_MissingRequiredProperty_FailsClearly()
    {
        using var workspace = new TempDirectory();
        using var document = JsonDocument.Parse(ValidConfig);
        var properties = document.RootElement.EnumerateObject()
            .Where(property => property.Name != "exclusionsFile")
            .Select(property => $"\"{property.Name}\": {property.Value.GetRawText()}");
        workspace.WriteFile("tools/analyzer-gate/config.json", $"{{{string.Join(",", properties)}}}");

        var loaded = AnalyzerGateConfiguration.TryLoad(workspace.Root, null, out _, out var error);

        loaded.ShouldBeFalse();
        error.ShouldNotBeNull().ShouldContain("exclusionsFile");
    }

    [Fact]
    public void TryLoad_EmptyPlatformHeadPrefixes_IsAllowed()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "tools/analyzer-gate/config.json",
            ValidConfig.Replace(
                """
                "platformHeadPrefixes": [
                    "src/App.Android/",
                    "src/App.Browser/",
                    "src/App.iOS/"
                  ]
                """,
                "\"platformHeadPrefixes\": []",
                StringComparison.Ordinal));

        var loaded = AnalyzerGateConfiguration.TryLoad(workspace.Root, null, out var config, out var error);

        loaded.ShouldBeTrue(error);
        config.ShouldNotBeNull().PlatformHeadPrefixes.ShouldBeEmpty();
    }

    [Fact]
    public void PrefixClassification_DistinguishesAnalyzedStyleOnlyAndPlatformHeadFiles()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile("tools/analyzer-gate/config.json", ValidConfig);
        AnalyzerGateConfiguration.TryLoad(workspace.Root, null, out var config, out _).ShouldBeTrue();
        config.ShouldNotBeNull();

        config.IsAnalyzedFile("src/App/Feature.cs").ShouldBeTrue();
        config.IsGatedFile("src/App/Feature.cs").ShouldBeTrue();
        config.IsStyleOnlyProject("src/App/App.csproj").ShouldBeFalse();

        config.IsStyleOnlyFile("src/App.Desktop/Main.cs").ShouldBeTrue();
        config.IsGatedFile("src/App.Desktop/Main.cs").ShouldBeTrue();
        config.IsStyleOnlyProject("src/App.Desktop/App.Desktop.csproj").ShouldBeTrue();

        config.IsGatedFile("tests/App.Test/FeatureTests.cs").ShouldBeTrue();
        config.IsPlatformHeadFile("src/App.Android/MainActivity.cs").ShouldBeTrue();
        config.IsGatedFile("src/App.Android/MainActivity.cs").ShouldBeFalse();
        config.IsGatedFile("tools/analyzer-gate/config.json").ShouldBeFalse();
    }

    [Fact]
    public void Prefixes_NormalizeBackslashesAndMissingTrailingSlash()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "tools/analyzer-gate/config.json",
            ValidConfig
                .Replace("\"src/App/\"", "\"src\\\\App\"", StringComparison.Ordinal)
                .Replace("\"tests/App.Test/\"", "\"./tests/App.Test\"", StringComparison.Ordinal));

        var loaded = AnalyzerGateConfiguration.TryLoad(workspace.Root, null, out var config, out var error);

        loaded.ShouldBeTrue(error);
        config.ShouldNotBeNull();
        config.AnalyzedProjectPrefixes.ShouldContain("src/App/");
        config.StyleOnlyProjectPrefixes.ShouldContain("tests/App.Test/");
    }

    [Fact]
    public void TryValidateCodeMetricsProject_FailsWhenProjectDoesNotExist()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile("tools/analyzer-gate/config.json", ValidConfig);
        AnalyzerGateConfiguration.TryLoad(workspace.Root, null, out var config, out _).ShouldBeTrue();

        config!.TryValidateCodeMetricsProject(workspace.Root, out var error).ShouldBeFalse();
        error.ShouldNotBeNull().ShouldContain("src/App/App.csproj");
    }

    [Theory]
    [InlineData(".")]
    [InlineData("./")]
    public void TryLoad_RepositoryRootPrefix_MatchesAllRepositoryRelativeFiles(string rootPrefix)
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "tools/analyzer-gate/config.json",
            ValidConfig.Replace("\"src/App/\"", $"\"{rootPrefix}\"", StringComparison.Ordinal));
        AnalyzerGateConfiguration.TryLoad(workspace.Root, null, out var config, out var error).ShouldBeTrue(error);

        config!.IsGatedFile("src/App/Feature.cs").ShouldBeTrue();
        config.IsGatedFile("tests/App.Test/FeatureTests.cs").ShouldBeTrue();
        config.IsGatedFile("tools/analyzer-gate/config.json").ShouldBeTrue();
    }

    [Fact]
    public void IsGatedFile_ExcludesPlatformHeadsEvenWhenIncludedByABroaderPrefix()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "tools/analyzer-gate/config.json",
            ValidConfig
                .Replace("\"src/App/\"", "\"src/\"", StringComparison.Ordinal)
                .Replace(
                    """
                    "src/App.Android/",
                            "src/App.Browser/",
                            "src/App.iOS/"
                    """,
                    "\"src/App.Android/\"",
                    StringComparison.Ordinal));
        AnalyzerGateConfiguration.TryLoad(workspace.Root, null, out var config, out var error).ShouldBeTrue(error);

        config!.IsGatedFile("src/App/Feature.cs").ShouldBeTrue();
        config.IsPlatformHeadFile("src/App.Android/MainActivity.cs").ShouldBeTrue();
        config.IsGatedFile("src/App.Android/MainActivity.cs").ShouldBeFalse();
    }

    [Fact]
    public void TryValidateCodeMetricsProject_SucceedsWhenProjectExists()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile("tools/analyzer-gate/config.json", ValidConfig);
        workspace.WriteFile("src/App/App.csproj", "<Project />");
        AnalyzerGateConfiguration.TryLoad(workspace.Root, null, out var config, out _).ShouldBeTrue();

        config!.TryValidateCodeMetricsProject(workspace.Root, out var error).ShouldBeTrue(error);
    }
}
