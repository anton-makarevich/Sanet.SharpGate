using Shouldly;

namespace Sanet.SharpGate.Tests;

public class GitDiffTests
{
    [Fact]
    public void ChangedAndDeletedFiles_HandleRenamesAndDeletions()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile("src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        workspace.WriteFile("src/App/Old.cs", "public class Old;");
        workspace.WriteFile("src/App/Removed.cs", "public class Removed;");
        workspace.WriteFile("src/App/Keep.cs", "public class Keep;");
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        ProcessRunner.RunGit(workspace.Root, "checkout", "--quiet", "-b", "feature");
        ProcessRunner.RunGit(workspace.Root, "mv", "src/App/Old.cs", "src/App/New.cs");
        File.Delete(Path.Combine(workspace.Root, "src", "App", "Removed.cs"));
        workspace.WriteFile("src/App/Added.cs", "public class Added;");
        ProcessRunner.CommitAll(workspace.Root, "rename, delete, add");

        var changed = Program.ChangedFiles(workspace.Root, "main", "*.cs");
        var deleted = Program.DeletedFiles(workspace.Root, "main", "*.cs");
        var renamed = Program.RenamedFileSources(workspace.Root, "main", "*.cs");

        changed.ShouldNotBeNull().ShouldBe(["src/App/Added.cs", "src/App/New.cs"]);
        deleted.ShouldNotBeNull().ShouldBe(["src/App/Old.cs", "src/App/Removed.cs"]);
        renamed.ShouldNotBeNull()["src/App/New.cs"].ShouldBe("src/App/Old.cs");
    }

    [Fact]
    public void FindNewSuppressions_UsesOriginalPathForRenamedFileBaseline()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile("src/App/App.csproj", "<Project />");
        workspace.WriteFile(
            "src/App/Old.cs",
            """
            public class Example
            {
            #pragma warning disable CA1506
                public void Run() { }
            #pragma warning restore CA1506
            }
            """);
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        ProcessRunner.RunGit(workspace.Root, "checkout", "--quiet", "-b", "feature");
        ProcessRunner.RunGit(workspace.Root, "mv", "src/App/Old.cs", "src/App/New.cs");
        workspace.WriteFile(
            "src/App/New.cs",
            """
            // comment edit only
            public class Example
            {
            #pragma warning disable CA1506
                public void Run() { }
            #pragma warning restore CA1506
            }
            """);
        ProcessRunner.CommitAll(workspace.Root, "rename");

        var renamed = Program.RenamedFileSources(workspace.Root, "main", "*.cs");
        var projects = new SortedDictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["src/App/App.csproj"] = ["src/App/New.cs"]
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
            "main",
            projects,
            configuration,
            rules,
            renamed!);

        failures.ShouldBeEmpty();
    }

    [Fact]
    public void RenamedFileSources_ComposesChainedRenames()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile("src/App/A.csproj", "<Project />");
        workspace.WriteFile("src/App/A.cs", "public class A;");
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        ProcessRunner.RunGit(workspace.Root, "checkout", "--quiet", "-b", "feature");
        ProcessRunner.RunGit(workspace.Root, "mv", "src/App/A.csproj", "src/App/B.csproj");
        ProcessRunner.RunGit(workspace.Root, "mv", "src/App/A.cs", "src/App/B.cs");
        ProcessRunner.CommitAll(workspace.Root, "first rename");
        ProcessRunner.RunGit(workspace.Root, "mv", "src/App/B.csproj", "src/App/C.csproj");
        ProcessRunner.RunGit(workspace.Root, "mv", "src/App/B.cs", "src/App/C.cs");

        var projects = Program.RenamedFileSources(workspace.Root, "main", "*.csproj");
        var sources = Program.RenamedFileSources(workspace.Root, "main", "*.cs");

        projects.ShouldNotBeNull()["src/App/C.csproj"].ShouldBe("src/App/A.csproj");
        sources.ShouldNotBeNull()["src/App/C.cs"].ShouldBe("src/App/A.cs");
    }

    [Fact]
    public void RenamedFileSources_DoesNotFollowRenamesFromTheSameStage()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile(
            "src/App/A.cs",
            "// baseline file A\npublic class Alpha { public int Value => 1; }\n");
        workspace.WriteFile(
            "src/App/AA.cs",
            "// baseline file AA\npublic class AlsoAlpha { public int Value => 2; }\n");
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        ProcessRunner.RunGit(workspace.Root, "checkout", "--quiet", "-b", "feature");
        ProcessRunner.RunGit(workspace.Root, "mv", "src/App/A.cs", "src/App/B.cs");
        ProcessRunner.CommitAll(workspace.Root, "commit A to B");
        ProcessRunner.RunGit(workspace.Root, "mv", "src/App/AA.cs", "src/App/A.cs");
        ProcessRunner.RunGit(workspace.Root, "mv", "src/App/B.cs", "src/App/C.cs");

        var renamed = Program.RenamedFileSources(workspace.Root, "main", "*.cs");

        renamed.ShouldNotBeNull()["src/App/A.cs"].ShouldBe("src/App/AA.cs");
        renamed["src/App/C.cs"].ShouldBe("src/App/A.cs");
    }

    [Fact]
    public void ResolveBase_ExplicitMissingBase_Fails()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile("File.cs", "public class Example;");
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        var previous = Environment.GetEnvironmentVariable("ANALYZER_BASE");
        var originalError = Console.Error;
        using var error = new StringWriter();
        try
        {
            Environment.SetEnvironmentVariable("ANALYZER_BASE", "does-not-exist");
            Console.SetError(error);

            var resolved = Program.ResolveBase(workspace.Root);

            resolved.ShouldBeNull();
            error.ToString().ShouldContain("Base 'does-not-exist' not found");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANALYZER_BASE", previous);
            Console.SetError(originalError);
        }
    }

    [Fact]
    public void ResolveBase_DefaultMissingOriginMain_FallsBackToMain()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile("File.cs", "public class Example;");
        ProcessRunner.CommitAll(workspace.Root, "baseline");

        var previous = Environment.GetEnvironmentVariable("ANALYZER_BASE");
        var originalError = Console.Error;
        using var error = new StringWriter();
        try
        {
            Environment.SetEnvironmentVariable("ANALYZER_BASE", null);
            Console.SetError(error);

            var resolved = Program.ResolveBase(workspace.Root);

            resolved.ShouldBe("main");
            error.ToString().ShouldContain("falling back to 'main'");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANALYZER_BASE", previous);
            Console.SetError(originalError);
        }
    }

    [Fact]
    public void ResolveBaseCommit_DivergedRef_ReturnsMergeBaseCommit()
    {
        using var workspace = new TempDirectory();
        ProcessRunner.InitializeRepository(workspace.Root);
        workspace.WriteFile("File.cs", "public class File;");
        ProcessRunner.CommitAll(workspace.Root, "base");
        var baseCommit = ProcessRunner.Run(workspace.Root, "git", ["rev-parse", "HEAD"]).Output.Trim();

        ProcessRunner.RunGit(workspace.Root, "checkout", "--quiet", "-b", "feature");
        workspace.WriteFile("Feature.cs", "public class Feature;");
        ProcessRunner.CommitAll(workspace.Root, "feature");

        ProcessRunner.RunGit(workspace.Root, "checkout", "--quiet", "main");
        workspace.WriteFile("Main.cs", "public class Main;");
        ProcessRunner.CommitAll(workspace.Root, "advance main");
        ProcessRunner.RunGit(workspace.Root, "checkout", "--quiet", "feature");

        Program.ResolveBaseCommit(workspace.Root, "main").ShouldBe(baseCommit);
    }

    [Fact]
    public void Relativize_NormalizesGeneratedPathsForWindowsAndLinuxSpellings()
    {
        using var workspace = new TempDirectory();
        var absolute = Path.Combine(workspace.Root, "src", "App", "A.cs");

        Program.Relativize(workspace.Root, absolute).ShouldBe("src/App/A.cs");
        Program.Relativize(workspace.Root, "./src/App/A.cs").ShouldBe("src/App/A.cs");
        Program.Relativize(workspace.Root, "src/App/A.cs").ShouldBe("src/App/A.cs");
    }

    [Fact]
    public void ReadReport_RelativizesPathsAndStripsWarningPrefix()
    {
        using var workspace = new TempDirectory();
        var sourcePath = Path.Combine(workspace.Root, "src", "App", "A.cs");
        var reportPath = workspace.WriteFile(
            "report.json",
            $$"""
            [
              {
                "FilePath": {{System.Text.Json.JsonSerializer.Serialize(sourcePath)}},
                "FileChanges": [
                  {
                    "DiagnosticId": "CA1506",
                    "FormatDescription": "warning CA1506: Avoid excessive class coupling",
                    "LineNumber": 12
                  }
                ]
              }
            ]
            """);

        var findings = Program.ReadReport(workspace.Root, reportPath);

        var finding = findings.ShouldHaveSingleItem();
        finding.File.ShouldBe("src/App/A.cs");
        finding.Line.ShouldBe(12);
        finding.Rule.ShouldBe("CA1506");
        finding.Message.ShouldBe("Avoid excessive class coupling");
    }
}
