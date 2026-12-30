using Shouldly;

namespace Sanet.SharpGate.Tests;

public class ConditionalCompilationTests
{
    [Theory]
    [InlineData("A", true, true)]
    [InlineData("!A", false, false)]
    [InlineData("!!A", true, true)]
    [InlineData("A && B", true, true)]
    [InlineData("A || B", true, true)]
    [InlineData("A == B", true, true)]
    [InlineData("A != B", false, false)]
    [InlineData("true && !false", true, true)]
    [InlineData("false || true", true, true)]
    [InlineData("(A || B) && C", true, true)]
    [InlineData("!(!A)", true, true)]
    public void Analyze_ExpressionWithDefinedSymbols_EvaluatesActiveAndCertainty(
        string expression,
        bool expectedActive,
        bool expectedCertain)
    {
        var state = Evaluate(
            expression,
            ["A", "B", "C"],
            unknownSymbol: false);

        state.IsActive.ShouldBe(expectedActive);
        state.IsCertain.ShouldBe(expectedCertain);
    }

    [Theory]
    [InlineData("U", true, false)]
    [InlineData("A", false, false)]
    [InlineData("!A", true, true)]
    [InlineData("A && B", false, false)]
    [InlineData("A || B", false, false)]
    [InlineData("A == B", true, true)]
    [InlineData("A != B", false, false)]
    [InlineData("(A || B) && C", false, false)]
    [InlineData("U || A", true, false)]
    [InlineData("U && A", false, false)]
    [InlineData("A || U", true, false)]
    [InlineData("A && U", false, false)]
    [InlineData("U == A", true, false)]
    [InlineData("U != A", true, false)]
    [InlineData("!U", true, false)]
    [InlineData("true || U", true, true)]
    [InlineData("false && U", false, false)]
    public void Analyze_ExpressionWithUnknownSymbol_EvaluatesThreeValuedLogic(
        string expression,
        bool expectedActive,
        bool expectedCertain)
    {
        var state = Evaluate(
            expression,
            [],
            unknownSymbol: true);

        state.IsActive.ShouldBe(expectedActive);
        state.IsCertain.ShouldBe(expectedCertain);
    }

    [Theory]
    [InlineData("A &&")]
    [InlineData("A ||")]
    [InlineData("A ==")]
    [InlineData("(A")]
    [InlineData("1")]
    [InlineData("A % B")]
    public void Analyze_MalformedCondition_TreatsBranchAsMaybeActive(string expression)
    {
        var state = Evaluate(expression, ["A"]);

        state.IsActive.ShouldBeTrue();
        state.IsCertain.ShouldBeFalse();
        state.Chain.ShouldStartWith($"if:{expression.Replace(" ", string.Empty)}:unknown");
    }

    [Fact]
    public void StateAt_OffsetPastLastLine_ReturnsUnconditionalActiveState()
    {
        var lines = ConditionalCompilation.ReadLines("#if A\ncontent\n#endif\n");
        var states = ConditionalCompilation.Analyze(lines, ["A"]);

        var state = ConditionalCompilation.StateAt(lines, states, lines[^1].Offset + 100);

        state.Chain.ShouldBeEmpty();
        state.IsActive.ShouldBeTrue();
        state.IsCertain.ShouldBeTrue();
    }

    private static ConditionalLine Evaluate(
        string expression,
        IReadOnlyCollection<string> predefinedSymbols,
        bool unknownSymbol = false)
    {
        var prefix = unknownSymbol ? "#if 1\n#define U\n#endif\n" : string.Empty;
        var lines = ConditionalCompilation.ReadLines($"{prefix}#if {expression}\ncontent\n#endif\n");
        var states = ConditionalCompilation.Analyze(lines, predefinedSymbols);
        var contentIndex = lines.FindIndex(line => line.Text == "content");

        return states[contentIndex];
    }
}
