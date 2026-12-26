using Shouldly;

namespace Sanet.SharpGate.Tests;

public class ArgumentParsingTests
{
    [Fact]
    public void TryParseArguments_ConsumesOptionTerminator()
    {
        var parsed = Program.TryParseArguments(
            ["--config", "custom.json", "--", "--config", "file.cs"],
            out var configPath,
            out var files,
            out var error);

        parsed.ShouldBeTrue(error);
        configPath.ShouldBe("custom.json");
        files.ShouldBe(["--config", "file.cs"]);
    }

    [Fact]
    public void TryParseArguments_TrailingOptionTerminator_PreservesDiffMode()
    {
        var parsed = Program.TryParseArguments(["--"], out var configPath, out var files, out var error);

        parsed.ShouldBeTrue(error);
        configPath.ShouldBeNull();
        files.ShouldBeEmpty();
    }

    [Fact]
    public void FindProject_SearchesTheRepositoryRootForRootLevelProject()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile("App.csproj", "<Project />");
        workspace.WriteFile("src/App/A.cs", "public class A;");
        workspace.WriteFile("src/App/App.csproj", "<Project />");

        Program.FindProject(workspace.Root, "src/App/A.cs").ShouldBe("src/App/App.csproj");

        File.Delete(Path.Combine(workspace.Root, "src", "App", "App.csproj"));
        Program.FindProject(workspace.Root, "src/App/A.cs").ShouldBe("App.csproj");
    }

    [Fact]
    public void FindProject_ReturnsNullWhenDirectoryHasMultipleProjects()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile("App.csproj", "<Project />");
        workspace.WriteFile("Other.csproj", "<Project />");
        workspace.WriteFile("src/App/A.cs", "public class A;");

        Program.FindProject(workspace.Root, "src/App/A.cs").ShouldBeNull();
    }
}
