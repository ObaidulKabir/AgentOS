using AgentOS.Language.Diagnostics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

public class LexerTests
{
    private static List<Token> Lex(string source, out DiagnosticBag diagnostics)
    {
        diagnostics = new DiagnosticBag();
        return new Lexer(source, diagnostics).Tokenize();
    }

    [Fact]
    public void Keywords_AreRecognized()
    {
        var tokens = Lex("agent application capability where", out _);
        Assert.Equal(SyntaxKind.AgentKeyword, tokens[0].Kind);
        Assert.Equal(SyntaxKind.ApplicationKeyword, tokens[1].Kind);
        Assert.Equal(SyntaxKind.CapabilityKeyword, tokens[2].Kind);
        Assert.Equal(SyntaxKind.WhereKeyword, tokens[3].Kind);
        Assert.Equal(SyntaxKind.EndOfFile, tokens[4].Kind);
    }

    [Fact]
    public void Identifiers_AreNotConfusedWithKeywordPrefixes()
    {
        var tokens = Lex("agentic", out _);
        Assert.Equal(SyntaxKind.Identifier, tokens[0].Kind);
        Assert.Equal("agentic", tokens[0].Text);
    }

    [Theory]
    [InlineData("42", SyntaxKind.IntLiteral, 42L)]
    [InlineData("3.14", SyntaxKind.DecimalLiteral, 3.14)]
    public void NumericLiterals_ProduceCorrectValue(string text, SyntaxKind kind, object expected)
    {
        var tokens = Lex(text, out var diagnostics);
        Assert.Empty(diagnostics.Diagnostics);
        Assert.Equal(kind, tokens[0].Kind);
        if (kind == SyntaxKind.IntLiteral)
            Assert.Equal((long)expected, tokens[0].Value);
        else
            Assert.Equal((decimal)(double)expected, tokens[0].Value);
    }

    [Fact]
    public void MagnitudeSuffix_FoldsIntoIntegerAtLexTime()
    {
        var tokens = Lex("128k", out var diagnostics);
        Assert.Empty(diagnostics.Diagnostics);
        Assert.Equal(SyntaxKind.IntLiteral, tokens[0].Kind);
        Assert.Equal(128_000L, tokens[0].Value);
    }

    [Fact]
    public void StringLiteral_UnescapesStandardEscapes()
    {
        var tokens = Lex(@"'hello\nworld'", out var diagnostics);
        Assert.Empty(diagnostics.Diagnostics);
        Assert.Equal(SyntaxKind.StringLiteral, tokens[0].Kind);
        Assert.Equal("hello\nworld", tokens[0].Value);
    }

    [Fact]
    public void UnterminatedStringLiteral_ReportsDiagnostic()
    {
        Lex("'unterminated", out var diagnostics);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "AOL1003");
    }

    [Fact]
    public void TripleQuotedString_DedentsCommonIndentation()
    {
        var source = "\"\"\"\n    line one\n    line two\n    \"\"\"";
        var tokens = Lex(source, out var diagnostics);
        Assert.Empty(diagnostics.Diagnostics);
        Assert.Equal(SyntaxKind.TripleQuotedString, tokens[0].Kind);
        Assert.Equal("line one\nline two", tokens[0].Value);
    }

    [Fact]
    public void LineComment_IsLexedButDocCommentDistinguished()
    {
        var tokens = Lex("// plain\n/// doc\nagent", out _);
        Assert.Equal(SyntaxKind.LineComment, tokens[0].Kind);
        Assert.Equal(SyntaxKind.DocComment, tokens[1].Kind);
        Assert.Equal(SyntaxKind.AgentKeyword, tokens[2].Kind);
    }

    [Fact]
    public void Punctuation_DisambiguatesTwoCharacterOperators()
    {
        var tokens = Lex("<= >= == != && || ?? ?. ..", out var diagnostics);
        Assert.Empty(diagnostics.Diagnostics);
        SyntaxKind[] expected =
        [
            SyntaxKind.LessEquals, SyntaxKind.GreaterEquals, SyntaxKind.EqualsEquals,
            SyntaxKind.BangEquals, SyntaxKind.AmpAmp, SyntaxKind.PipePipe,
            SyntaxKind.QuestionQuestion, SyntaxKind.QuestionDot, SyntaxKind.DotDot,
        ];
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], tokens[i].Kind);
    }

    [Fact]
    public void UnknownCharacter_ReportsDiagnosticAndProducesBadToken()
    {
        var tokens = Lex("#", out var diagnostics);
        Assert.Equal(SyntaxKind.BadToken, tokens[0].Kind);
        Assert.Contains(diagnostics.Diagnostics, d => d.Code == "AOL1000");
    }
}
