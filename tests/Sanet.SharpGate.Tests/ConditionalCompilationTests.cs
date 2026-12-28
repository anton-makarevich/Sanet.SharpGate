using Shouldly;

namespace Sanet.SharpGate.Tests;

public class ConditionalCompilationTests
{
    [Theory]
    [InlineData("A", true, true)]
    [InlineData("A || B", true, true)]
    [InlineData("B || A", true, true)]
    [InlineData("B || false", false, false)]
    [InlineData("A && B", false, false)]
    [InlineData("B && C", false, false)]
    [InlineData("A && true", true, true)]
    [InlineData("A == true", true, true)]
    [InlineData("A != true", false, false)]
    [InlineData("B == false", true, true)]
    [InlineData("A == B", false, false)]
    [InlineData("(A || B) && !B", true, true)]
    [InlineData("!false", true, true)]
    [InlineData("A ||", true, false)]
    [InlineData("A &&", true, false)]
    [InlineData("A ==", true, false)]
    [InlineData("(A || B", true, false)]
    [InlineData("A & B", true, false)]
    public void Analyze_WithPredefinedSymbols_EvaluatesCompoundExpressions(
        string expression,
        bool expectedActive,
        bool expectedCertain)
    {
        var state = EvaluateIfBody($"#if {expression}", ["A"]);

        state.IsActive.ShouldBe(expectedActive, expression);
        state.IsCertain.ShouldBe(expectedCertain, expression);
    }

    [Theory]
    [InlineData("UNKNOWN && true", true, false)]
    [InlineData("UNKNOWN && false", false, false)]
    [InlineData("UNKNOWN || false", true, false)]
    [InlineData("UNKNOWN || true", true, true)]
    [InlineData("UNKNOWN == true", true, false)]
    [InlineData("true == UNKNOWN", true, false)]
    [InlineData("!UNKNOWN", true, false)]
    public void Analyze_WithoutPredefinedSymbols_TreatsUnresolvedSymbolsAsUnknown(
        string expression,
        bool expectedActive,
        bool expectedCertain)
    {
        var state = EvaluateIfBody($"#if {expression}", null);

        state.IsActive.ShouldBe(expectedActive, expression);
        state.IsCertain.ShouldBe(expectedCertain, expression);
    }

    private static ConditionalLine EvaluateIfBody(
        string directive,
        IReadOnlyCollection<string>? predefinedSymbols)
    {
        var lines = ConditionalCompilation.ReadLines($"{directive}\nbody\n#endif\n");
        var states = ConditionalCompilation.Analyze(lines, predefinedSymbols);
        return states[1];
    }
}
