using AgentOS.Language.Diagnostics;
using AgentOS.Language.Evaluation;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

public class EvaluatorTests
{
    private static object? Eval(string source, EvalContext? context = null)
    {
        var diagnostics = new DiagnosticBag();
        var tokens = new Lexer(source, diagnostics).Tokenize();
        var expr = new Parser(tokens, diagnostics).ParseExpression();
        Assert.Empty(diagnostics.Diagnostics);
        return Evaluator.Evaluate(expr, context ?? EvalContext.Empty);
    }

    // The same representative expression set as spikes/cel-spike/TestCase.cs (ADR-0035's
    // validation spike), now parsed with AgentOS.Language's own parser and run through its own
    // evaluator instead of a third-party candidate — this is the check that our owned pipeline
    // agrees with what the spike already validated against Celly and TELUS Cel.
    [Theory]
    [InlineData("1 + 2 * 3", 7L)]
    [InlineData("10 / 3", 3L)]
    [InlineData("5 > 3 && 2 < 4", true)]
    [InlineData("'hello ' + 'world'", "hello world")]
    [InlineData("size('hello')", 5L)]
    [InlineData("'hello'.contains('ell')", true)]
    [InlineData("'hello'.startsWith('he')", true)]
    [InlineData("size([1, 2, 3])", 3L)]
    [InlineData("[1, 2, 3][1]", 2L)]
    [InlineData("3 in [1, 2, 3]", true)]
    [InlineData("[1, 2, 3].all(x, x > 0)", true)]
    [InlineData("[1, 2, 3].exists(x, x == 2)", true)]
    public void SpikeRepresentativeSet_MatchesSpikeExpectedValues(string source, object expected)
    {
        var actual = Eval(source);
        if (expected is long l) Assert.Equal(l, actual);
        else Assert.Equal(expected, actual);
    }

    [Fact]
    public void MapLiteral_BareKey_IsEvaluatedAsAnExpression_NotAnImplicitStringLiteral()
    {
        // Real CEL semantics, not JS/Python object-literal sugar: {case: 'x'} evaluates the
        // identifier 'case' as a key, which is unbound here — a fixed string key needs quotes.
        var ex = Assert.Throws<EvaluationException>(() => Eval("{case: 'x'}"));
        Assert.Contains("Unbound identifier 'case'", ex.Message);
    }

    [Fact]
    public void MapLiteral_QuotedKey_ProducesAFixedStringKey()
    {
        var map = Assert.IsType<Dictionary<string, object?>>(Eval("{'case': 'x'}"));
        Assert.Equal("x", map["case"]);
    }

    [Fact]
    public void Decimal_Addition()
    {
        Assert.Equal(4.0m, Eval("2.5 + 1.5"));
    }

    [Fact]
    public void ListMap_ReturnsTransformedList()
    {
        var result = Assert.IsType<List<object?>>(Eval("[1, 2, 3].map(x, x * 2)"));
        Assert.Equal([2L, 4L, 6L], result);
    }

    [Fact]
    public void ListFilter_ReturnsMatchingElements()
    {
        var result = Assert.IsType<List<object?>>(Eval("[1, 2, 3].filter(x, x > 1)"));
        Assert.Equal([2L, 3L], result);
    }

    [Fact]
    public void Ternary_SelectsBranchByCondition()
    {
        var context = EvalContext.Empty.WithVariable("x", 5L);
        Assert.Equal("pos", Eval("x > 0 ? 'pos' : 'nonpos'", context));
    }

    [Fact]
    public void Identifier_FromContext_Resolves()
    {
        var context = EvalContext.Empty.WithVariable("claims", new List<object?> { 1L, 2L, 3L });
        Assert.Equal(true, Eval("size(claims) >= 3", context));
    }

    [Fact]
    public void UnboundIdentifier_ThrowsEvaluationException()
    {
        var ex = Assert.Throws<EvaluationException>(() => Eval("noSuchVariable"));
        Assert.Contains("Unbound identifier", ex.Message);
    }

    [Fact]
    public void DivisionByZero_ThrowsEvaluationException()
    {
        Assert.Throws<EvaluationException>(() => Eval("10 / 0"));
    }

    [Theory]
    [InlineData("2 USD", 2, "USD")]
    [InlineData("30 min", 30, "min")]
    [InlineData("80%", 80, "%")]
    public void QuantityLiteral_EvaluatesToQuantityValue(string source, int number, string unit)
    {
        var q = Assert.IsType<Quantity>(Eval(source));
        Assert.Equal(number, q.Number);
        Assert.Equal(unit, q.Unit);
    }

    [Fact]
    public void Quantities_OfSameUnit_AddTogether()
    {
        var q = Assert.IsType<Quantity>(Eval("2 USD + 3 USD"));
        Assert.Equal(5, q.Number);
        Assert.Equal("USD", q.Unit);
    }

    [Fact]
    public void Quantities_OfDifferentUnits_CannotCombine()
    {
        var ex = Assert.Throws<EvaluationException>(() => Eval("2 USD + 3 min"));
        Assert.Contains("different units", ex.Message);
    }

    [Fact]
    public void Quantity_ScaledByScalar_KeepsUnit()
    {
        var q = Assert.IsType<Quantity>(Eval("2 USD * 3"));
        Assert.Equal(6, q.Number);
        Assert.Equal("USD", q.Unit);
    }

    [Fact]
    public void MemberAccess_OnMap_ResolvesField()
    {
        var context = EvalContext.Empty.WithVariable("event", new Dictionary<string, object?> { ["severity"] = "high" });
        Assert.Equal("high", Eval("event.severity", context));
    }

    [Fact]
    public void MemberAccess_OnNonMap_ThrowsWithClearMessage()
    {
        var context = EvalContext.Empty.WithVariable("x", 5L);
        var ex = Assert.Throws<EvaluationException>(() => Eval("x.field", context));
        Assert.Contains("only map values support member access", ex.Message);
    }

    [Fact]
    public void OptionalMemberAccess_OnMissingField_ReturnsNull()
    {
        var context = EvalContext.Empty.WithVariable("event", new Dictionary<string, object?>());
        Assert.Null(Eval("event?.missing", context));
    }

    [Fact]
    public void RangeMembership_InclusiveOnBothEnds()
    {
        Assert.Equal(true, Eval("3 in 3..50"));
        Assert.Equal(true, Eval("50 in 3..50"));
        Assert.Equal(false, Eval("51 in 3..50"));
    }

    [Theory]
    [InlineData("sum([1, 2, 3])", 6L)]
    [InlineData("min([3, 1, 2])", 1L)]
    [InlineData("max([3, 1, 2])", 3L)]
    public void CollectionHelpers_ComputeCorrectly(string source, object expected)
    {
        Assert.Equal(expected, Eval(source));
    }

    [Fact]
    public void Distinct_RemovesDuplicatesPreservingOrder()
    {
        var result = Assert.IsType<List<object?>>(Eval("distinct([1, 2, 2, 3, 1])"));
        Assert.Equal([1L, 2L, 3L], result);
    }

    [Fact]
    public void NestedMacro_CanReferenceOuterLoopVariable()
    {
        // Lexical scoping check: the inner macro's body can still see the outer loop variable.
        var result = Eval("[1, 2].all(x, [10, 20].exists(y, y == x * 10))");
        Assert.Equal(true, result);
    }

    [Theory]
    [InlineData("distinct([1, 1.0, 2, 1.5, 1.50])", 3L)]
    [InlineData("distinct(['a', 'A', 'a'])", 2L)]
    [InlineData("distinct([1 USD, 1.0 USD, 1 EUR])", 2L)]
    [InlineData("distinct([1, '1', true, true, null, null, [1], [1.0]])", 5L)]
    [InlineData("distinct([])", 0L)]
    public void Distinct_KeepsTheFirstOfEqualValues(string source, long left) => Assert.Equal(left, Eval($"size({source})"));

    [Fact]
    public void Steps_LimitAnEvaluation_OnlyWhenTheyAreGiven()
    {
        const string Source = "[1, 2, 3].all(a, [1, 2, 3].all(b, a + b > 0))";

        Assert.Equal(true, Eval(Source));
        Assert.Equal(true, Eval(Source, new EvalContext(new Dictionary<string, object?>(), steps: new EvalSteps(1_000))));
        Assert.Throws<EvaluationException>(() => Eval(Source, new EvalContext(new Dictionary<string, object?>(), steps: new EvalSteps(20))));
    }
}
