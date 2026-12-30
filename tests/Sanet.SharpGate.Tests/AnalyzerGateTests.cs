using Shouldly;

namespace Sanet.SharpGate.Tests;

public class AnalyzerGateTests
{
    [Fact]
    public void MaskComments_PreservesStringLiteralsWhileMaskingComments()
    {
        const string source = """
            // leading comment
            var text = "/* literal */"; /* trailing */
            var value = 1;
            """;

        var masked = Program.MaskComments(source);

        masked.ShouldNotContain("leading comment");
        masked.ShouldNotContain("trailing");
        masked.ShouldContain("\"/* literal */\"");
        masked.ShouldContain("var value = 1;");
        masked.Length.ShouldBe(source.Length);
        masked.Count(character => character == '\n').ShouldBe(source.Count(character => character == '\n'));
    }

    [Fact]
    public void MaskLiteralsAndComments_VerbatimIdentifier_IsNotTreatedAsLiteral()
    {
        const string source = "var @class = 1; // note";

        var masked = Program.MaskLiteralsAndComments(source);

        masked.ShouldStartWith("var @class = 1;");
        masked.ShouldNotContain("note");
        masked.Length.ShouldBe(source.Length);
    }

    [Fact]
    public void MaskLiteralsAndComments_CharacterLiteralWithEscapedQuote_MasksContent()
    {
        const string source = """
            var result = '\'' == 'x';
            """;

        var masked = Program.MaskLiteralsAndComments(source);

        masked.ShouldBe("var result = '  ' == ' ';");
    }

    [Fact]
    public void MaskLiteralsAndComments_DoubledQuoteInsideVerbatimString_DoesNotEndLiteral()
    {
        const string source = """
            var text = @"a""b"; // trailing
            """;

        var masked = Program.MaskLiteralsAndComments(source);

        masked.ShouldBe("var text =  \"    \";" + new string(' ', 12));
    }

    [Fact]
    public void MaskLiteralsAndComments_LineCommentInsideInterpolationHole_MasksComment()
    {
        const string source = """
            var text = $"{1 // note
                + 2}";
            """;

        var masked = Program.MaskLiteralsAndComments(source);

        masked.ShouldNotContain("note");
        masked.ShouldNotContain("+ 2");
        masked.Count(character => character == '\n').ShouldBe(source.Count(character => character == '\n'));
        masked.Length.ShouldBe(source.Length);
    }

    [Fact]
    public void MaskLiteralsAndComments_NestedBracesAndBracketsInInterpolationHole_MaskWholeHole()
    {
        const string source = """
            var text = $"{new int[] { 1, 2 }.Length}"; // note
            """;

        var masked = Program.MaskLiteralsAndComments(source);

        masked.ShouldNotContain("Length");
        masked.ShouldNotContain("note");
        masked.ShouldStartWith("var text = ");
        masked.Length.ShouldBe(source.Length);
    }

    [Theory]
    [InlineData("var text = \"unfinished", "unfinished")]
    [InlineData("var text = \"\"\"unfinished", "unfinished")]
    [InlineData("var text = 1; /* unfinished", "unfinished")]
    public void MaskLiteralsAndComments_UnterminatedToken_MasksThroughEndOfSource(
        string source,
        string forbidden)
    {
        var masked = Program.MaskLiteralsAndComments(source);

        masked.ShouldNotContain(forbidden);
        masked.Length.ShouldBe(source.Length);
        masked.Count(character => character == '\n').ShouldBe(source.Count(character => character == '\n'));
    }
}
