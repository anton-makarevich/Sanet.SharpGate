using Shouldly;

namespace Sanet.SharpGate.Tests;

public class RoslynProjectCompilationTests
{
    [Fact]
    public void GlobalUsingsLines_ExplicitUsings_OverrideImplicitUsingsAndPreserveKind()
    {
        var evaluation = new ProjectEvaluation(
            "net11.0",
            [],
            new HashSet<string>(StringComparer.Ordinal),
            implicitUsings: true,
            usings:
            [
                new ProjectUsing("System.Text", null, false),
                new ProjectUsing("System.Math", null, true),
                new ProjectUsing("System.Collections.Generic", "Collections", false),
                new ProjectUsing(" ", null, false)
            ]);

        var lines = RoslynProjectCompilation.GlobalUsingsLines(evaluation);

        lines.ShouldBe(
        [
            "global using System.Text;",
            "global using static System.Math;",
            "global using Collections = System.Collections.Generic;"
        ]);
    }

    [Fact]
    public void GlobalUsingsLines_ImplicitUsingsWithoutExplicitUsings_ReturnsDefaultSet()
    {
        var evaluation = new ProjectEvaluation(
            "net11.0",
            [],
            new HashSet<string>(StringComparer.Ordinal),
            implicitUsings: true,
            usings: []);

        var lines = RoslynProjectCompilation.GlobalUsingsLines(evaluation);

        lines.ShouldBe(
        [
            "global using System;",
            "global using System.Collections.Generic;",
            "global using System.IO;",
            "global using System.Linq;",
            "global using System.Net.Http;",
            "global using System.Threading;",
            "global using System.Threading.Tasks;"
        ]);
    }

    [Fact]
    public void GlobalUsingsLines_WithoutImplicitOrExplicitUsings_ReturnsEmpty()
    {
        var evaluation = new ProjectEvaluation(
            "net11.0",
            [],
            new HashSet<string>(StringComparer.Ordinal),
            implicitUsings: false,
            usings: []);

        RoslynProjectCompilation.GlobalUsingsLines(evaluation).ShouldBeEmpty();
    }
}
