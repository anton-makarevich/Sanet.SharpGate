using Shouldly;

namespace Sanet.SharpGate.Tests;

public class MsBuildProjectEvaluationTests
{
    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net11.0</TargetFramework>
            <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
            <EnableExtra>false</EnableExtra>
            <EnableImported>true</EnableImported>
          </PropertyGroup>
          <Import Project="imports.props" />
          <ItemGroup>
            <Compile Include="Excluded/Aliases.cs" Exclude="Excluded/Aliases.cs" />
            <Compile Include="Disabled/Aliases.cs" Condition="'$(EnableExtra)' == 'true'" />
            <Compile Include="Ordered/First.cs;Ordered/Second.cs" />
            <Compile Remove="Ordered/Second.cs" />
            <Compile Include="Ordered/Second.cs" />
            <Compile Include="Main.cs" />
          </ItemGroup>
        </Project>
        """;

    private static List<string> Aliases(string repoRoot, string projectFile) =>
        Program.FindProjectGlobalAliases(repoRoot, projectFile);

    [Fact]
    public void FindProjectGlobalAliases_UsesMsBuildEvaluationAndImports()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/App/Directory.Build.props",
            """
            <Project>
              <PropertyGroup>
                <AliasFolder>Active</AliasFolder>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="$(AliasFolder)/Aliases.cs" />
              </ItemGroup>
            </Project>
            """);
        workspace.WriteFile(
            "src/App/Directory.Build.targets",
            """
            <Project>
              <ItemGroup>
                <Compile Include="Target/Aliases.cs" />
              </ItemGroup>
            </Project>
            """);
        workspace.WriteFile(
            "src/App/imports.props",
            """
            <Project>
              <ItemGroup Condition="'$(EnableImported)' == 'true'">
                <Compile Include="Imported/Aliases.cs" />
              </ItemGroup>
            </Project>
            """);
        workspace.WriteFile(
            "src/App/Active/Aliases.cs",
            "global using ActiveAlias = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;");
        workspace.WriteFile(
            "src/App/Imported/Aliases.cs",
            "global using ImportedAlias = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;");
        workspace.WriteFile(
            "src/App/Target/Aliases.cs",
            "global using TargetAlias = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;");
        workspace.WriteFile(
            "src/App/Ordered/First.cs",
            "global using OrderedFirstAlias = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;");
        workspace.WriteFile(
            "src/App/Ordered/Second.cs",
            "global using OrderedSecondAlias = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;");
        workspace.WriteFile(
            "src/App/Excluded/Aliases.cs",
            "global using ExcludedAlias = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;");
        workspace.WriteFile(
            "src/App/Disabled/Aliases.cs",
            "global using DisabledAlias = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;");
        workspace.WriteFile("src/App/Main.cs", "public class Main;");
        workspace.WriteFile("src/App/App.csproj", Project);

        Aliases(workspace.Root, "src/App/App.csproj").ShouldBe(
            ["ActiveAlias", "ImportedAlias", "OrderedFirstAlias", "OrderedSecondAlias", "TargetAlias"]);
    }

    [Fact]
    public void FindBaselineProjectGlobalAliases_UsesBaselineCompileItems()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/App/Aliases.cs",
            "global using Hidden = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;");
        workspace.WriteFile("src/App/Example.cs", "public class Example;");
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <Compile Remove="Aliases.cs" />
              </ItemGroup>
            </Project>
            """);
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        Program.FindBaselineProjectGlobalAliases(workspace.Root, "HEAD", "src/App/App.csproj")
            .ShouldBeEmpty();
        Aliases(workspace.Root, "src/App/App.csproj").ShouldBeEmpty();
    }

    [Fact]
    public void FindNewSuppressions_UsesProjectAliasesAndDefineConstants()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/App/Aliases.cs",
            "global using Hidden = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;");
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <DefineConstants>$(DefineConstants);FEATURE</DefineConstants>
              </PropertyGroup>
            </Project>
            """);
        workspace.WriteFile("src/App/Example.cs", "public class Example;\n");
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        workspace.WriteFile(
            "src/App/Example.cs",
            """
            public class Example
            {
            #if FEATURE
                [Hidden("Design", "CA1506:Avoid excessive class coupling")]
                public void Run() { }
            #endif
            }
            """);

        var projects = new SortedDictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["src/App/App.csproj"] = ["src/App/Example.cs"]
        };
        var configuration = new AnalyzerGateConfiguration(
            ["src/App/"],
            [],
            [],
            "CodeMetricsConfig.txt",
            "src/App/App.csproj",
            "tools/analyzer-gate/exclusions.txt");
        var rules = EditorConfigRuleSet.Parse(
            """
            root = true

            [*.cs]
            dotnet_diagnostic.CA1506.severity = warning
            """);

        var failures = Program.FindNewSuppressions(
            workspace.Root,
            "HEAD",
            projects,
            configuration,
            rules,
            new Dictionary<string, string>(StringComparer.Ordinal));

        var failure = failures.ShouldHaveSingleItem();
        failure.ShouldContain("CA1506");
        failure.ShouldContain("if:FEATURE:true");
    }

    [Fact]
    public void FindNewSuppressions_ExcludedAliasFileDoesNotProvideAlias()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/App/ExcludedAliases.cs",
            "global using Hidden = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;");
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <Compile Remove="ExcludedAliases.cs" />
              </ItemGroup>
            </Project>
            """);
        workspace.WriteFile("src/App/Example.cs", "public class Example;\n");
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        workspace.WriteFile(
            "src/App/Example.cs",
            """
            public class Example
            {
                [Hidden("Design", "CA1506:Avoid excessive class coupling")]
                public void Run() { }
            }
            """);

        var projects = new SortedDictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["src/App/App.csproj"] = ["src/App/Example.cs"]
        };
        var configuration = new AnalyzerGateConfiguration(
            ["src/App/"],
            [],
            [],
            "CodeMetricsConfig.txt",
            "src/App/App.csproj",
            "tools/analyzer-gate/exclusions.txt");
        var rules = EditorConfigRuleSet.Parse(
            """
            root = true

            [*.cs]
            dotnet_diagnostic.CA1506.severity = warning
            """);

        Program.FindNewSuppressions(
                workspace.Root,
                "HEAD",
                projects,
                configuration,
                rules,
                new Dictionary<string, string>(StringComparer.Ordinal))
            .ShouldBeEmpty();
    }

    [Fact]
    public void FindNewSuppressions_UsesSdkGeneratedDefineConstants()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        workspace.WriteFile("src/App/Example.cs", "public class Example;\n");
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        workspace.WriteFile(
            "src/App/Example.cs",
            """
            public class Example
            {
            #if NET11_0_OR_GREATER
                [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1506:Avoid excessive class coupling")]
                public void Run() { }
            #endif
            }
            """);

        var failures = FindNewSuppressions(workspace.Root, "HEAD", "src/App/App.csproj", "src/App/Example.cs");

        var failure = failures.ShouldHaveSingleItem();
        failure.ShouldContain("CA1506");
        failure.ShouldContain("if:NET11_0_OR_GREATER:true");
    }

    [Fact]
    public void Evaluate_MultiTargetProject_ThrowsClearError()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
              </PropertyGroup>
            </Project>
            """);
        workspace.WriteFile("src/App/Example.cs", "public class Example;\n");

        var exception = Should.Throw<ProjectEvaluationException>(
            () => MsBuildProjectEvaluator.Evaluate(workspace.Root, "src/App/App.csproj"));

        exception.Message.ShouldContain("multi-target projects are not supported");
        exception.Message.ShouldContain("net10.0;net11.0");
    }

    [Fact]
    public void FindNewSuppressions_UsesEvaluatedUsingItems()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <Using Include="System.Diagnostics.CodeAnalysis" />
                <Using Include="System.Diagnostics.CodeAnalysis.SuppressMessageAttribute" Alias="Hidden" />
              </ItemGroup>
            </Project>
            """);
        workspace.WriteFile("src/App/Example.cs", "public class Example;\n");
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        workspace.WriteFile(
            "src/App/Example.cs",
            """
            public class Example
            {
                [SuppressMessage("Design", "CA1506:Avoid excessive class coupling")]
                public void First() { }

                [Hidden("Design", "CA1506:Avoid excessive class coupling")]
                public void Second() { }
            }
            """);

        var failures = FindNewSuppressions(workspace.Root, "HEAD", "src/App/App.csproj", "src/App/Example.cs");

        failures.Count.ShouldBe(2);
        failures.ShouldAllBe(failure => failure.Contains("CA1506", StringComparison.Ordinal));
        failures.ShouldContain(failure => failure.Contains("member:Example.First()", StringComparison.Ordinal));
        failures.ShouldContain(failure => failure.Contains("member:Example.Second()", StringComparison.Ordinal));
    }

    [Fact]
    public void FindNewSuppressions_HandlesExcludedFileSymmetricallyAcrossRevisions()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <Compile Remove="Example.cs" />
              </ItemGroup>
            </Project>
            """);
        workspace.WriteFile(
            "src/App/Example.cs",
            """
            public class Example
            {
            #pragma warning disable CA1506
                public void Run() { }
            #pragma warning restore CA1506
            }
            """);
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        workspace.WriteFile(
            "src/App/Example.cs",
            """
            // comment edit only
            public class Example
            {
            #pragma warning disable CA1506
                public void Run() { }
            #pragma warning restore CA1506
            }
            """);

        FindNewSuppressions(workspace.Root, "HEAD", "src/App/App.csproj", "src/App/Example.cs")
            .ShouldBeEmpty();
    }

    [Fact]
    public void FindNewSuppressions_ResolvesRenamedProjectBaseline()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/App/Old.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        workspace.WriteFile(
            "src/App/Example.cs",
            """
            public class Example
            {
            #pragma warning disable CA1506
                public void Run() { }
            #pragma warning restore CA1506
            }
            """);
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        ProcessRunner.RunGit(workspace.Root, "checkout", "--quiet", "-b", "feature");
        ProcessRunner.RunGit(workspace.Root, "mv", "src/App/Old.csproj", "src/App/New.csproj");
        workspace.WriteFile(
            "src/App/Example.cs",
            """
            // comment edit only
            public class Example
            {
            #pragma warning disable CA1506
                public void Run() { }
            #pragma warning restore CA1506
            }
            """);
        ProcessRunner.CommitAll(workspace.Root, "rename project");

        FindNewSuppressions(workspace.Root, "main", "src/App/New.csproj", "src/App/Example.cs")
            .ShouldBeEmpty();
    }

    [Fact]
    public void FindSuspiciousRecordEqualityFindings_UsesEvaluatedGlobalUsings()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <Using Include="Custom" />
              </ItemGroup>
            </Project>
            """);
        workspace.WriteFile(
            "src/App/CustomCollection.cs",
            """
            namespace Custom;

            public sealed class Collection<T>;
            """);
        workspace.WriteFile("src/App/Example.cs", "public class Example;\n");
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        workspace.WriteFile(
            "src/App/Example.cs",
            """
            public record Example(Collection<int> Items);
            """);

        var findings = Program.FindSuspiciousRecordEqualityFindings(
            workspace.Root,
            "HEAD",
            ProjectMap("src/App/App.csproj", "src/App/Example.cs"),
            new SortedDictionary<string, List<string>>(StringComparer.Ordinal));

        findings.ShouldBeEmpty();
    }

    [Fact]
    public void FindSuspiciousRecordEqualityFindings_DeletionOnlyDiffUsesRestoredSettingsForCurrent()
    {
        using var workspace = new TempDirectory();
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
        workspace.WriteFile(
            "src/App/Member.cs",
            """
            namespace Sample;

            public partial record Example(List<int> Items);
            """);
        workspace.WriteFile(
            "src/App/Equality.cs",
            """
            namespace Sample;

            #if RESTORED
            public partial record Example
            {
                public virtual bool Equals(Example? other) => other is not null;
                public override int GetHashCode() => 0;
            }
            #endif
            """);
        workspace.WriteFile("src/App/Unrelated.cs", "public class Unrelated;\n");
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");
        File.Delete(Path.Combine(workspace.Root, "src", "App", "Unrelated.cs"));

        var deletedFiles = new SortedDictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["src/App/App.csproj"] = ["src/App/Unrelated.cs"]
        };
        var findings = Program.FindSuspiciousRecordEqualityFindings(
            workspace.Root,
            "HEAD",
            new SortedDictionary<string, List<string>>(StringComparer.Ordinal),
            deletedFiles);

        findings.ShouldBeEmpty();
    }

    [Fact]
    public void BaselineSnapshot_IncludesFilesIgnoredByExportIgnore()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(".gitattributes", "src/App/Secret.cs export-ignore\n");
        workspace.WriteFile("src/App/Secret.cs", "public class Secret;");
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        using var snapshot = BaselineSnapshot.Create(workspace.Root, "HEAD");

        File.Exists(Path.Combine(snapshot.Root, "src", "App", "Secret.cs")).ShouldBeTrue();
    }

    [Fact]
    public void FindNewSuppressions_RestoresBaselineProjects()
    {
        using var workspace = new TempDirectory();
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
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");
        ProcessRunner.Run(
                workspace.Root,
                "dotnet",
                ["restore", "src/App/App.csproj", "--verbosity", "quiet"])
            .ExitCode.ShouldBe(0);

        workspace.WriteFile(
            "src/App/Example.cs",
            """
            // comment edit only
            public class Example
            {
            #if RESTORED
                [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1506:Avoid excessive class coupling")]
                public void Run() { }
            #endif
            }
            """);

        FindNewSuppressions(workspace.Root, "HEAD", "src/App/App.csproj", "src/App/Example.cs")
            .ShouldBeEmpty();
    }

    [Fact]
    public void FindNewSuppressions_MatchesSoleBaselineTargetAfterRetarget()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        workspace.WriteFile(
            "src/App/Example.cs",
            """
            public class Example
            {
            #pragma warning disable CA1506
                public void Run() { }
            #pragma warning restore CA1506
            }
            """);
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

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
            "src/App/Example.cs",
            """
            // comment edit only
            public class Example
            {
            #pragma warning disable CA1506
                public void Run() { }
            #pragma warning restore CA1506
            }
            """);

        FindNewSuppressions(workspace.Root, "HEAD", "src/App/App.csproj", "src/App/Example.cs")
            .ShouldBeEmpty();
    }

    [Fact]
    public void FindSuspiciousRecordEqualityFindings_MatchesSoleBaselineTargetAfterRetarget()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        workspace.WriteFile(
            "src/App/Member.cs",
            """
            namespace Sample;

            public partial record Example(List<int> Items);
            """);
        workspace.WriteFile(
            "src/App/Equality.cs",
            """
            namespace Sample;

            public partial record Example
            {
                public virtual bool Equals(Example? other) => other is not null;
                public override int GetHashCode() => 0;
            }
            """);
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        File.Delete(Path.Combine(workspace.Root, "src", "App", "Equality.cs"));

        var deletedFiles = new SortedDictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["src/App/App.csproj"] = ["src/App/Equality.cs"]
        };
        var findings = Program.FindSuspiciousRecordEqualityFindings(
            workspace.Root,
            "HEAD",
            new SortedDictionary<string, List<string>>(StringComparer.Ordinal),
            deletedFiles);

        findings.ShouldHaveSingleItem().Message.ShouldContain("'Items'");
    }

    [Fact]
    public void FindSuspiciousRecordEqualityFindings_AnalyzesChangedExcludedFiles()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile(
            "src/App/App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <Compile Remove="Excluded.cs" />
              </ItemGroup>
            </Project>
            """);
        workspace.WriteFile("src/App/Excluded.cs", "public class Excluded;\n");
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        workspace.WriteFile(
            "src/App/Excluded.cs",
            """
            public record Excluded(List<int> Items);
            """);

        var findings = Program.FindSuspiciousRecordEqualityFindings(
            workspace.Root,
            "HEAD",
            ProjectMap("src/App/App.csproj", "src/App/Excluded.cs"),
            new SortedDictionary<string, List<string>>(StringComparer.Ordinal));

        findings.ShouldHaveSingleItem().Message.ShouldContain("'Items'");
    }

    private static SortedDictionary<string, List<string>> ProjectMap(
        string project,
        string file) =>
        new(StringComparer.Ordinal) { [project] = [file] };

    private static List<string> FindNewSuppressions(
        string repoRoot,
        string baseRef,
        string project,
        string file)
    {
        var projects = new SortedDictionary<string, List<string>>(StringComparer.Ordinal)
        {
            [project] = [file]
        };
        var configuration = new AnalyzerGateConfiguration(
            ["src/App/"],
            [],
            [],
            "CodeMetricsConfig.txt",
            "src/App/App.csproj",
            "tools/analyzer-gate/exclusions.txt");
        var rules = EditorConfigRuleSet.Parse(
            """
            root = true

            [*.cs]
            dotnet_diagnostic.CA1506.severity = warning
            """);
        return Program.FindNewSuppressions(
            repoRoot,
            baseRef,
            projects,
            configuration,
            rules,
            new Dictionary<string, string>(StringComparer.Ordinal));
    }

    [Fact]
    public void Restore_WhenRestoreFails_ThrowsProjectEvaluationException()
    {
        using var workspace = new TempDirectory();

        var exception = Should.Throw<ProjectEvaluationException>(
            () => MsBuildProjectEvaluator.Restore(workspace.Root, "missing/App.csproj"));

        exception.Message.ShouldContain("MSBuild restore failed for 'missing/App.csproj'");
    }

    [Fact]
    public void BaselineSnapshotCreate_WithUnknownBaseRef_ThrowsAndCleansTemporaryFiles()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile("src/App/App.csproj", "<Project />");
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        var tempPath = Path.GetTempPath();
        var baselineDirsBefore = Directory.GetDirectories(tempPath, "sharpgate-baseline-*")
            .ToHashSet(StringComparer.Ordinal);
        var indexFilesBefore = Directory.GetFiles(tempPath, "sharpgate-baseline-*.index")
            .ToHashSet(StringComparer.Ordinal);

        var exception = Should.Throw<ProjectEvaluationException>(
            () => BaselineSnapshot.Create(workspace.Root, "missing-base-ref"));

        exception.Message.ShouldContain("could not read baseline revision 'missing-base-ref'");
        Directory.GetDirectories(tempPath, "sharpgate-baseline-*")
            .ShouldBe(baselineDirsBefore, ignoreOrder: true);
        Directory.GetFiles(tempPath, "sharpgate-baseline-*.index")
            .ShouldBe(indexFilesBefore, ignoreOrder: true);
    }

    [Fact]
    public void EvaluateBaseline_WhenProjectIsAbsentFromBaseline_ReturnsEmptyEvaluation()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile("src/App/App.csproj", "<Project />");
        ProcessRunner.InitializeRepository(workspace.Root);
        ProcessRunner.CommitAll(workspace.Root, "baseline");
        workspace.WriteFile("src/New/New.csproj", "<Project />");

        using var context = new AnalysisContext(workspace.Root);
        var evaluation = context.EvaluateBaseline("HEAD", "src/New/New.csproj");

        evaluation.TargetFramework.ShouldBeNull();
        evaluation.CompileItems.ShouldBeEmpty();
        evaluation.DefineConstants.ShouldBeEmpty();
        evaluation.ImplicitUsings.ShouldBeFalse();
        evaluation.Usings.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("<ItemGroup><Compile Include=\"Disabled.cs\" Condition=\"'$(IncludeDisabled)' == 'true'\" /></ItemGroup>")]
    [InlineData("<Import Project=\"disabled.targets\" Condition=\"'$(IncludeDisabled)' == 'true'\" />")]
    public void Evaluate_LegacyProjectWithConditionalItems_DoesNotEnumerateLegacySources(string projectBody)
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile("Legacy.csproj", $"<Project>{projectBody}</Project>");
        workspace.WriteFile("Legacy.cs", "public class Legacy;");

        var evaluation = MsBuildProjectEvaluator.Evaluate(workspace.Root, "Legacy.csproj");

        evaluation.CompileItems.ShouldBeEmpty();
    }
}
