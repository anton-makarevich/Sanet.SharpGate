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

        changed.ShouldNotBeNull().ShouldBe(["src/App/Added.cs", "src/App/New.cs"]);
        deleted.ShouldNotBeNull().ShouldBe(["src/App/Old.cs", "src/App/Removed.cs"]);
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
