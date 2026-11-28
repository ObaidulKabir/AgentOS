using AgentOS.Language.Ast;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

public class ExpressionParserTests
{
    private static Expr ParseExpr(string source, out DiagnosticBag diagnostics)
    {
        diagnostics = new DiagnosticBag();
        var tokens = new Lexer(source, diagnostics).Tokenize();
        return new Parser(tokens, diagnostics).ParseExpression();
    }

    [Fact]
    public void ArithmeticPrecedence_MultiplicationBindsTighterThanAddition()
    {
        var expr = ParseExpr("1 + 2 * 3", out var d);
        Assert.Empty(d.Diagnostics);
        var add = Assert.IsType<BinaryExpr>(expr);
        Assert.Equal(BinaryOperator.Add, add.Operator);
        Assert.IsType<IntLiteralExpr>(add.Left);
        var mul = Assert.IsType<BinaryExpr>(add.Right);
        Assert.Equal(BinaryOperator.Multiply, mul.Operator);
    }

    [Fact]
    public void LogicalAnd_BindsTighterThanOr()
    {
        var expr = ParseExpr("a || b && c", out var d);
        Assert.Empty(d.Diagnostics);
        var or = Assert.IsType<BinaryExpr>(expr);
        Assert.Equal(BinaryOperator.Or, or.Operator);
        var and = Assert.IsType<BinaryExpr>(or.Right);
        Assert.Equal(BinaryOperator.And, and.Operator);
    }

    [Fact]
    public void MemberAndCall_ChainCorrectly()
    {
        // From the Market Brief example (AOL §2): gather.output
        var expr = ParseExpr("gather.output", out var d);
        Assert.Empty(d.Diagnostics);
        var member = Assert.IsType<MemberAccessExpr>(expr);
        Assert.Equal("output", member.Member);
        Assert.IsType<IdentifierExpr>(member.Target);
    }

    [Fact]
    public void Call_WithMemberArgument_ParsesLikeBriefAcceptanceExample()
    {
        // BriefAcceptance(gather.output) — AOL §2
        var expr = ParseExpr("BriefAcceptance(gather.output)", out var d);
        Assert.Empty(d.Diagnostics);
        var call = Assert.IsType<CallExpr>(expr);
        Assert.IsType<IdentifierExpr>(call.Callee);
        Assert.Single(call.Arguments);
        Assert.IsType<MemberAccessExpr>(call.Arguments[0]);
    }

    [Fact]
    public void SizeFunction_ParsesAsCallOnIdentifier()
    {
        var expr = ParseExpr("size(sources) >= 1", out var d);
        Assert.Empty(d.Diagnostics);
        var cmp = Assert.IsType<BinaryExpr>(expr);
        Assert.Equal(BinaryOperator.GreaterOrEqual, cmp.Operator);
        var call = Assert.IsType<CallExpr>(cmp.Left);
        Assert.Equal("size", Assert.IsType<IdentifierExpr>(call.Callee).Name);
    }

    [Fact]
    public void RangeMembership_ParsesInWithDotDot()
    {
        var expr = ParseExpr("size(claims) in 3..50", out var d);
        Assert.Empty(d.Diagnostics);
        var inExpr = Assert.IsType<BinaryExpr>(expr);
        Assert.Equal(BinaryOperator.In, inExpr.Operator);
        var range = Assert.IsType<RangeExpr>(inExpr.Right);
        Assert.Equal(3L, Assert.IsType<IntLiteralExpr>(range.Low).Value);
        Assert.Equal(50L, Assert.IsType<IntLiteralExpr>(range.High).Value);
    }

    [Theory]
    [InlineData("2 USD", 2, "USD")]
    [InlineData("30 min", 30, "min")]
    [InlineData("80%", 80, "%")]
    public void QuantityLiterals_FoldNumberAndUnit(string source, int number, string unit)
    {
        var expr = ParseExpr(source, out var d);
        Assert.Empty(d.Diagnostics);
        var qty = Assert.IsType<QuantityLiteralExpr>(expr);
        Assert.Equal(number, qty.Number);
        Assert.Equal(unit, qty.Unit);
    }

    [Fact]
    public void Percent_WithoutAdjacency_IsModuloNotQuantity()
    {
        // "a % b" (spaced) must stay the modulo operator, not a quantity.
        var expr = ParseExpr("10 % 3", out var d);
        Assert.Empty(d.Diagnostics);
        // "10" is NOT adjacent to '%' (there's a space), so it should parse as modulo.
        var bin = Assert.IsType<BinaryExpr>(expr);
        Assert.Equal(BinaryOperator.Modulo, bin.Operator);
    }

    [Fact]
    public void Ternary_ParsesConditionTrueFalse()
    {
        var expr = ParseExpr("x > 0 ? 'pos' : 'nonpos'", out var d);
        Assert.Empty(d.Diagnostics);
        var ternary = Assert.IsType<TernaryExpr>(expr);
        Assert.IsType<BinaryExpr>(ternary.Condition);
        Assert.Equal("pos", Assert.IsType<StringLiteralExpr>(ternary.WhenTrue).Value);
        Assert.Equal("nonpos", Assert.IsType<StringLiteralExpr>(ternary.WhenFalse).Value);
    }

    [Fact]
    public void ListLiteral_ParsesElements()
    {
        var expr = ParseExpr("[1, 2, 3]", out var d);
        Assert.Empty(d.Diagnostics);
        var list = Assert.IsType<ListExpr>(expr);
        Assert.Equal(3, list.Elements.Count);
    }

    [Fact]
    public void IndexAccess_ParsesOnListLiteral()
    {
        var expr = ParseExpr("[1, 2, 3][1]", out var d);
        Assert.Empty(d.Diagnostics);
        var index = Assert.IsType<IndexExpr>(expr);
        Assert.IsType<ListExpr>(index.Target);
        Assert.Equal(1L, Assert.IsType<IntLiteralExpr>(index.Index).Value);
    }

    [Fact]
    public void UnaryNot_ParsesOverComparison()
    {
        var expr = ParseExpr("!(x > 0)", out var d);
        Assert.Empty(d.Diagnostics);
        var unary = Assert.IsType<UnaryExpr>(expr);
        Assert.Equal(UnaryOperator.Not, unary.Operator);
    }

    [Fact]
    public void OptionDefault_ParsesCoalesce()
    {
        var expr = ParseExpr("a?.b ?? d", out var d);
        Assert.Empty(d.Diagnostics);
        var coalesce = Assert.IsType<CoalesceExpr>(expr);
        var member = Assert.IsType<MemberAccessExpr>(coalesce.Left);
        Assert.True(member.Optional);
    }
}
