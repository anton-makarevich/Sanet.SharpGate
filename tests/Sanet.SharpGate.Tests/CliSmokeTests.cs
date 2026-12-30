using Shouldly;

namespace Sanet.SharpGate.Tests;

public class CliSmokeTests
{
    private const string ValidConfig = """
        {
          "analyzedProjectPrefixes": ["src/App/"],
          "styleOnlyProjectPrefixes": ["tests/App.Tests/"],
          "platformHeadPrefixes": [],
          "codeMetricsConfigPath": "CodeMetricsConfig.txt",
          "codeMetricsConfigValidationProject": "src/App/App.csproj",
          "exclusionsFile": "tools/analyzer-gate/exclusions.txt"
        }
        """;

    private const string MinimalEditorConfig = """
        root = true

        [*.cs]
        dotnet_diagnostic.IDE0005.severity = warning
        """;

    [Fact]
    public void Cli_MissingConfig_FailsWithClearError()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);

        var result = RunTool(workspace.Root);

        result.ExitCode.ShouldBe(1);
        result.Output.ShouldContain("configuration file not found");
    }

    [Fact]
    public void Cli_CleanRepositoryWithNoChanges_Succeeds()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile("tools/analyzer-gate/config.json", ValidConfig);
        workspace.WriteFile(".editorconfig", MinimalEditorConfig);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        var result = RunTool(workspace.Root);

        result.ExitCode.ShouldBe(0);
        result.Output.ShouldContain("No changed C# files to analyze");
    }

    [Fact]
    public void Cli_CodeMetricsConfigChangeWithMissingValidationProject_FailsClearly()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile("tools/analyzer-gate/config.json", ValidConfig);
        workspace.WriteFile(".editorconfig", MinimalEditorConfig);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        var result = RunTool(workspace.Root, "CodeMetricsConfig.txt");

        result.ExitCode.ShouldBe(1);
        result.Output.ShouldContain("codeMetricsConfigValidationProject 'src/App/App.csproj' does not exist");
    }

    [Fact]
    public void Cli_ExplicitFileMode_IgnoresUnusedExclusions()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile(
            "tools/analyzer-gate/config.json",
            ValidConfig.Replace("\"src/App/\"", "\"tests/App.Tests/\"", StringComparison.Ordinal));
        workspace.WriteFile(
            "tests/App.Tests/App.Tests.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        workspace.WriteFile("tests/App.Tests/Class1.cs", "public class Class1;\n");
        workspace.WriteFile(".editorconfig", MinimalEditorConfig);
        workspace.WriteFile(
            "tools/analyzer-gate/exclusions.txt",
            "tests/App.Tests/Class1.cs:CA1506\n");
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        var result = RunTool(workspace.Root, "--config", "tools/analyzer-gate/config.json", "tests/App.Tests/Class1.cs");

        result.ExitCode.ShouldBe(0, result.Output);
        result.Output.ShouldContain("Analyzing changed file(s)");
        result.Output.ShouldNotContain("matched no finding");
    }

    [Fact]
    public void Cli_RestoresProjectsBeforeEvaluatingCustomChecks()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile("tools/analyzer-gate/config.json", ValidConfig);
        workspace.WriteFile(
            ".editorconfig",
            """
            root = true

            [*.cs]
            dotnet_diagnostic.CA1506.severity = warning
            """);
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        workspace.WriteFile(
            "src/App/Directory.Build.targets",
            """
            <Project>
              <Target Name="WriteRestoredProps" AfterTargets="Restore">
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/obj/restored.props" Lines="&lt;Project&gt;&lt;PropertyGroup&gt;&lt;DefineConstants&gt;RESTORED&lt;/DefineConstants&gt;&lt;/PropertyGroup&gt;&lt;/Project&gt;" Overwrite="true" />
              </Target>
              <Import Project="obj/restored.props" Condition="Exists('obj/restored.props')" />
            </Project>
            """);
        workspace.WriteFile("src/App/Example.cs", "public class Example;\n");
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        workspace.WriteFile(
            "src/App/Example.cs",
            """
            public class Example
            {
            #if RESTORED
                [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1506:Avoid excessive class coupling")]
                public void Run() { }
            #endif
            }
            """);

        var result = RunTool(workspace.Root, "src/App/Example.cs");

        result.ExitCode.ShouldBe(1);
        result.Output.ShouldContain("CA1506");
        result.Output.ShouldContain("if:RESTORED:true");
    }

    [Fact]
    public void Cli_DeletionOnlyDiff_DoesNotRestoreWorkingTreeProject()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile("tools/analyzer-gate/config.json", ValidConfig);
        workspace.WriteFile(".editorconfig", MinimalEditorConfig);
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        workspace.WriteFile(
            "src/App/Directory.Build.targets",
            """
            <Project>
              <Target Name="WriteRestoreMarker" AfterTargets="Restore">
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/restore-ran.txt" Lines="restored" Overwrite="true" />
              </Target>
            </Project>
            """);
        workspace.WriteFile("src/App/Class1.cs", "public class Class1;\n");
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        File.Delete(Path.Combine(workspace.Root, "src", "App", "Class1.cs"));

        var result = RunTool(workspace.Root);

        result.ExitCode.ShouldBe(0, result.Output);
        File.Exists(Path.Combine(workspace.Root, "src", "App", "restore-ran.txt")).ShouldBeFalse();
    }

    [Fact]
    public void Cli_RestoreFailure_FailsWithReadableError()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile("tools/analyzer-gate/config.json", ValidConfig);
        workspace.WriteFile(".editorconfig", MinimalEditorConfig);
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        workspace.WriteFile(
            "src/App/Directory.Build.targets",
            """
            <Project>
              <Target Name="BreakRestore" AfterTargets="Restore">
                <Error Text="RESTORE_FAILURE_MARKER" />
              </Target>
            </Project>
            """);
        workspace.WriteFile("src/App/Example.cs", "public class Example;\n");
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        var result = RunTool(workspace.Root, "src/App/Example.cs");

        result.ExitCode.ShouldBe(1);
        result.Output.ShouldContain("restore failed for src/App/App.csproj");
        result.Output.ShouldContain("RESTORE_FAILURE_MARKER");
    }

    [Fact]
    public void Cli_EvaluationFailure_FailsWithReadableError()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile("tools/analyzer-gate/config.json", ValidConfig);
        workspace.WriteFile(".editorconfig", MinimalEditorConfig);
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        workspace.WriteFile(
            "src/App/Directory.Build.targets",
            """
            <Project>
              <Target Name="BreakEvaluation" BeforeTargets="AddImplicitDefineConstants">
                <Error Text="EVALUATION_FAILURE_MARKER" />
              </Target>
            </Project>
            """);
        workspace.WriteFile("src/App/Example.cs", "public class Example;\n");
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        var result = RunTool(workspace.Root, "src/App/Example.cs");

        result.ExitCode.ShouldBe(1);
        result.Output.ShouldContain("MSBuild evaluation failed for 'src/App/App.csproj'");
        result.Output.ShouldContain("EVALUATION_FAILURE_MARKER");
    }

    [Fact]
    public void Cli_DeletionOnlyDiffWithBrokenBaselineEvaluation_FailsWithReadableError()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile("tools/analyzer-gate/config.json", ValidConfig);
        workspace.WriteFile(".editorconfig", MinimalEditorConfig);
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        workspace.WriteFile(
            "src/App/Directory.Build.targets",
            """
            <Project>
              <Target Name="BreakEvaluation" BeforeTargets="AddImplicitDefineConstants">
                <Error Text="DELETION_EVALUATION_FAILURE" />
              </Target>
            </Project>
            """);
        workspace.WriteFile("src/App/Example.cs", "public class Example;\n");
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        File.Delete(Path.Combine(workspace.Root, "src", "App", "Example.cs"));

        var result = RunTool(workspace.Root);

        result.ExitCode.ShouldBe(1);
        result.Output.ShouldContain("MSBuild evaluation failed for 'src/App/App.csproj'");
        result.Output.ShouldContain("DELETION_EVALUATION_FAILURE");
    }

    private static (int ExitCode, string Output) RunTool(string workingDirectory, params string[] arguments)
    {
        var dll = typeof(Program).Assembly.Location;
        var allArguments = new List<string> { dll };
        allArguments.AddRange(arguments);
        return ProcessRunner.Run(
            workingDirectory,
            "dotnet",
            allArguments,
            new Dictionary<string, string?> { ["ANALYZER_BASE"] = null });
    }
}
