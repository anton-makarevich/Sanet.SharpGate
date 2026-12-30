using Shouldly;

namespace Sanet.SharpGate.Tests;

public class RoslynProjectCompilationTests
{
    [Fact]
    public void GlobalUsingsLines_StaticUsing_GeneratesGlobalUsingStatic()
    {
        var evaluation = Evaluation(usings: [new ProjectUsing("System.Math", Alias: null, Static: true)]);

        RoslynProjectCompilation.GlobalUsingsLines(evaluation).ShouldBe(["global using static System.Math;"]);
    }

    [Fact]
    public void GlobalUsingsLines_ImplicitUsings_GeneratesDefaultUsings()
    {
        var evaluation = Evaluation(implicitUsings: true);

        var lines = RoslynProjectCompilation.GlobalUsingsLines(evaluation);

        lines.ShouldContain("global using System;");
        lines.ShouldContain("global using System.Collections.Generic;");
        lines.ShouldContain("global using System.Linq;");
        lines.ShouldContain("global using System.Threading.Tasks;");
    }

    [Fact]
    public void GlobalUsingsLines_ExplicitUsingsWithImplicitUsings_DoesNotAddDefaults()
    {
        var evaluation = Evaluation(
            implicitUsings: true,
            usings: [new ProjectUsing("System.Text", Alias: "Text", Static: false)]);

        RoslynProjectCompilation.GlobalUsingsLines(evaluation)
            .ShouldBe(["global using Text = System.Text;"]);
    }

    [Fact]
    public void Create_PreprocessorSymbolsAndCompileItems_BuildsCompilationWithParsedTrees()
    {
        using var workspace = new TempDirectory();
        workspace.WriteFile("First.cs", "#if FEATURE\npublic class Enabled;\n#endif\n");
        workspace.WriteFile("Second.cs", "public class Always;\n");
        var evaluation = new ProjectEvaluation(
            "net11.0",
            ["First.cs", "Second.cs", "Missing.cs"],
            new HashSet<string>(["FEATURE"], StringComparer.Ordinal),
            implicitUsings: false,
            usings: []);

        var project = RoslynProjectCompilation.Create(workspace.Root, evaluation);

        evaluation.TargetFramework.ShouldBe("net11.0");
        project.PreprocessorSymbols.ShouldBe(["FEATURE"]);
        project.Trees.Keys.ShouldBe(["First.cs", "Second.cs"]);
        project.Compilation.GetTypeByMetadataName("Enabled").ShouldNotBeNull();
        project.Compilation.GetTypeByMetadataName("Always").ShouldNotBeNull();
    }

    [Fact]
    public void Create_UnreadableCompileItem_ThrowsWithClearError()
    {
        using var workspace = new TempDirectory();
        var brokenPath = workspace.WriteFile("Broken.cs", "public class Broken;\n");
        workspace.WriteFile("Valid.cs", "public class Valid;\n");
        var evaluation = new ProjectEvaluation(
            "net11.0",
            ["Broken.cs", "Valid.cs"],
            new HashSet<string>(StringComparer.Ordinal),
            implicitUsings: false,
            usings: []);
        using FileStream? exclusiveLock = OperatingSystem.IsWindows()
            ? new FileStream(brokenPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
            : null;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(brokenPath, UnixFileMode.None);
        try
        {
            var exception = Should.Throw<ProjectEvaluationException>(
                () => RoslynProjectCompilation.Create(workspace.Root, evaluation));

            exception.Message.ShouldContain("could not read compile item 'Broken.cs'");
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(brokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    private static ProjectEvaluation Evaluation(
        bool implicitUsings = false,
        IReadOnlyList<ProjectUsing>? usings = null) =>
        new(
            "net11.0",
            [],
            new HashSet<string>(StringComparer.Ordinal),
            implicitUsings,
            usings ?? []);
}
