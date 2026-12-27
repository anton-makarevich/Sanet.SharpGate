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
}
