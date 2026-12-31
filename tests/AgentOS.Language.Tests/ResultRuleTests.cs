using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Results;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

/// <summary>What the compiler refuses about typed results, and reading one field of a published one (ADR-0065, point 7).</summary>
public class ResultRuleTests
{
    /// <summary>An application whose step <c>pay</c> is given <paramref name="argument"/>, for a parameter of type <paramref name="parameter"/>.</summary>
    private static string App(string argument, string parameter = "Decimal", string returns = "Invoice", string criterion = "Good(subject)", string evaluator = "invoice: Invoice") => $$"""
        module m
        enum Region { EU, UK }
        type Amount = Decimal
        type Positive = Decimal where value > 0
        type Supplier { name: Text  country: Region?  bank: Bank? }
        type Bank { code: Text }
        type Line { text: Text  amount: Decimal }
        union Paid { Yes(day: Date), No }
        artifact Invoice {
          supplier: Supplier
          lines: List<Line> where size(lines) >= 1
          total: Decimal
          tax: Positive
          net: Amount
          note: Text?
          paid: Paid
          tags: Map<Text, Text>
        }
        artifact Receipt { code: Text }
        capability Read(x: Text) -> {{returns}} { effects none }
        capability Pay(what: {{parameter}}) -> Receipt { effects none }
        agent A { role "x" provides Read, Pay }
        evaluator Good({{evaluator}}) -> Score
          implemented by dotnet "Demo.Good"
          effects none
        contract Fine() for Invoice { require {{criterion}} >= 1.0 }
        application App {
          input text: Text
          objective Do achievement {
            work read = Read(text) by A
            work pay = Pay({{argument}}) by A
          }
        }
        """;

    private static IReadOnlyList<Diagnostic> Check(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        Assert.Empty(diagnostics.Diagnostics);
        new Checker(module, diagnostics).Check();
        return [.. diagnostics.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)];
    }

    private static void Refuses(string source, string code, string message)
    {
        var error = Assert.Single(Check(source));
        Assert.Equal((code, message), (error.Code, error.Message));
    }

    [Theory]
    [InlineData("read.output", "Invoice")]
    [InlineData("read.output.total", "Decimal")]
    [InlineData("read.output.supplier", "Supplier")]
    [InlineData("read.output.supplier.name", "Text")]
    [InlineData("read.output.supplier.country", "Region?")]
    [InlineData("read.output.supplier.bank.code", "Text?")]
    [InlineData("read.output.lines", "List<Line>")]
    [InlineData("read.output.note", "Text?")]
    [InlineData("read.output.paid", "Paid")]
    // An alias is the same type, and a refined type can stand for the one it refines.
    [InlineData("read.output.net", "Decimal")]
    [InlineData("read.output.total", "Amount")]
    [InlineData("read.output.tax", "Decimal")]
    [InlineData("read.output.tax", "Positive")]
    public void AnArgumentCanNameAWholeResultOrOneFieldOfIt(string argument, string parameter) => Assert.Empty(Check(App(argument, parameter)));

    [Theory]
    [InlineData("read.output.totl", "'Invoice' has no field 'totl'. Its fields are: supplier, lines, total, tax, net, note, paid, tags")]
    [InlineData("read.output.supplier.nme", "'Supplier' has no field 'nme'. Its fields are: name, country, bank")]
    [InlineData("read.output.lines.amount", "'lines' of type 'List<Line>' is a list, and an item of a list cannot be read by name")]
    [InlineData("read.output.tags.colour", "'tags' of type 'Map<Text, Text>' is a map, and a value of a map cannot be read by name")]
    [InlineData("read.output.paid.day", "'paid' of type 'Paid' is a union, and which fields it has depends on its case")]
    [InlineData("read.output.total.amount", "'total' of type 'Decimal' has no fields")]
    public void AFieldThatIsNotThereIsRefusedAndTheReasonHelps(string argument, string reason) =>
        Refuses(App(argument), "AOL3049", $"Work item 'pay' reads '{argument}', but {reason}");

    [Fact]
    public void AResultOfTypeTextHasNoFields() =>
        Refuses(App("read.output.total", returns: "Text"), "AOL3049", "Work item 'pay' reads 'read.output.total', but the result is 'Text', which has no fields");

    [Theory]
    [InlineData("read.output.supplier.name", "Decimal", "which is 'Text', to the parameter 'what', which is 'Decimal'")]
    // A plain number was not checked against the rule of the refined type.
    [InlineData("read.output.total", "Positive", "which is 'Decimal', to the parameter 'what', which is 'Positive'")]
    [InlineData("read.output.note", "Text", "which may be absent, to the parameter 'what', which needs a value. Write its type as 'Text?', or make the field required")]
    [InlineData("read.output.supplier.bank.code", "Text", "which may be absent, to the parameter 'what', which needs a value. Write its type as 'Text?', or make the field required")]
    public void AFieldOfAnotherTypeOrOneThatMayBeAbsentIsRefused(string argument, string parameter, string reason) =>
        Refuses(App(argument, parameter), "AOL3050", $"Work item 'pay' gives '{argument}', {reason}");

    [Theory]
    [InlineData("size(read.output.lines)")]
    [InlineData("read.output.lines[0]")]
    [InlineData("read.output.total * 2")]
    [InlineData("read.output?.total")]
    public void AnythingWorkedOutFromAResultIsRefused(string argument) =>
        Refuses(App(argument), "AOL3051",
            $"Work item 'pay' is given '{argument}'. An argument names a whole result or one field of it, such as read.output.total, and works nothing out");

    [Fact]
    public void ACriterionCanNameOneFieldOfWhatItJudges() =>
        Assert.Empty(Check(App("read.output.total", criterion: "Good(subject.lines)", evaluator: "lines: List<Line>")));

    [Theory]
    [InlineData("Good(subject.lnes)", "lines: List<Line>", "AOL3049", "Contract 'Fine' reads 'subject.lnes', but 'Invoice' has no field 'lnes'. Its fields are: supplier, lines, total, tax, net, note, paid, tags")]
    [InlineData("Good(subject.total)", "lines: List<Line>", "AOL3050", "Contract 'Fine' gives 'subject.total', which is 'Decimal', to the parameter 'lines', which is 'List<Line>'")]
    [InlineData("Good(size(subject.lines))", "count: Int", "AOL3051",
        "Contract 'Fine' is given 'size(subject.lines)'. An argument names a whole result or one field of it, such as subject.total, and works nothing out")]
    public void ACriterionsArgumentIsHeldToTheSameRules(string criterion, string evaluator, string code, string message) =>
        Refuses(App("read.output.total", criterion: criterion, evaluator: evaluator), code, message);

    [Theory]
    [InlineData("artifact Receipt { code: Text  code: Int }", "'Receipt' names the field 'code' more than once")]
    [InlineData("artifact Receipt { made: Ref<Invoice> }", "No answer can be checked against the result type of 'Pay': ")]
    [InlineData("artifact Receipt { byDay: Map<Int, Text> }", "No answer can be checked against the result type of 'Pay': ")]
    public void AResultTypeThatNoAnswerCanHaveIsRefused(string receipt, string message)
    {
        var error = Assert.Single(Check(App("read.output.total").Replace("artifact Receipt { code: Text }", receipt, StringComparison.Ordinal)));
        Assert.Equal("AOL3052", error.Code);
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACapabilityThatIsOnlyATool_MayReturnWhatNoModelCouldAnswer() =>
        Assert.Empty(Check(App("read.output.total") + "\ncapability Search(q: Text) -> Ref<Invoice> { effects read.external }"));

    [Theory]
    [InlineData("n: Int where n > limit", "it names 'limit', which is not known here. A rule can name 'n', 'value' and the members of enums")]
    [InlineData("n: Int where n > code", "it names 'code', another field. A rule sees only its own value; a contract compares fields with each other")]
    [InlineData("n: Int where sise(n) > 1", "it calls 'sise', which is not a function a rule can use")]
    [InlineData("n: List<Line> where n.all(line, line.amont > 0)", "'Line' has no field 'amont'")]
    [InlineData("n: List<Line> where n.all(line)", "'all' needs a name for the item and a condition, such as lines.all(line, line.amount > 0)")]
    [InlineData("n: Money where n.amount > 0", "'amount' cannot be read from Money. Compare the whole amount, such as value > 0 EUR")]
    [InlineData("n: Int where n + 1", "it does not give true or false")]
    [InlineData("n: Tokens where n > 5", "it cannot be worked out for a value of type Tokens: ")]
    public void ARuleThatNothingCanMeetIsRefused(string field, string problem)
    {
        var error = Assert.Single(Check(App("read.output.total").Replace("Receipt { code: Text }", $"Receipt {{ code: Text  {field} }}", StringComparison.Ordinal)));
        Assert.Equal("AOL3053", error.Code);
        Assert.StartsWith("The rule of field 'Receipt.n' can never be met: " + problem, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("n: Int where n > 0")]
    [InlineData("n: Int where value > 0")]
    [InlineData("n: Int where n == 0 or 10 / n > 1")]
    [InlineData("n: Region where n == EU")]
    [InlineData("n: List<Line> where n.all(line, line.amount > 0 and size(line.text) in 1..80)")]
    [InlineData("n: List<Line> where n.filter(line, line.amount > 0).exists(line, startsWith(line.text, \"A\"))")]
    [InlineData("n: Money where n > 0 EUR")]
    [InlineData("n: Duration where n <= 2 hours")]
    [InlineData("n: Percentage where n <= 80%")]
    [InlineData("n: Paid where match n { Yes(day) -> true, No -> false }")]
    public void ARuleThatAValueCanMeetIsLeftAlone(string field) =>
        Assert.Empty(Check(App("read.output.total").Replace("Receipt { code: Text }", $"Receipt {{ code: Text  {field} }}", StringComparison.Ordinal)));

    [Fact]
    public void AnUnknownTypeIsReportedOnceAndNotAgainInOtherWords()
    {
        var error = Assert.Single(Check(App("read.output.total").Replace("Receipt { code: Text }", "Receipt { code: Txt }", StringComparison.Ordinal)));
        Assert.Equal("AOL3001", error.Code);
    }

    // ----- one field of a published result -----

    private const string Published = """{"supplier":{"name":"Acme \"N\"","country":"EU"},"lines":[{"text":"A","amount":1.50},{"text":"B","amount":2}],"total":3.50,"paid":{"case":"No"},"tags":{}}""";

    private static ResultType Invoice()
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(App("read.output.total"), diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        var compiled = Lowering.Lower(module, checker.Binder);
        Assert.True(ResultType.TryCreate(compiled, compiled.Nodes.OfType<CapabilityCsm>().Single(capability => capability.Name == "Read").ReturnType, out var type, out var reason), reason);
        return type;
    }

    [Theory]
    [InlineData("total", "3.50", "3.50")]
    [InlineData("supplier.name", "Acme \"N\"", "Acme \"N\"")]
    [InlineData("supplier.country", "EU", "EU")]
    [InlineData("supplier", """{"name":"Acme \"N\"","country":"EU"}""", "# name\nAcme \"N\"\n\n# country\nEU")]
    [InlineData("lines", """[{"text":"A","amount":1.50},{"text":"B","amount":2}]""", "# text\nA\n\n# amount\n1.50\n\n# text\nB\n\n# amount\n2")]
    [InlineData("note", null, null)]
    [InlineData("supplier.bank.code", null, null)]
    public void AFieldIsReadAsAValueForAStepAndAsTextForAJudge(string path, string? value, string? readable)
    {
        var type = Invoice();
        Assert.True(type.TryField(path.Split('.'), out var field, out _));

        Assert.Equal(value, type.FieldValue(Published, field));
        Assert.Equal(readable, type.ReadableField(Published, field));
    }

    [Theory]
    [InlineData("Not JSON.")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"supplier":"Acme","total":1}""")]
    [InlineData("""{"supplier":{"name":null}}""")]
    public void AFieldThatShouldBeThereAndIsNotIsNeverReadAsAbsent(string published)
    {
        var type = Invoice();
        Assert.True(type.TryField(["supplier", "name"], out var field, out _));

        Assert.Throws<ArgumentException>(() => type.FieldValue(published, field));
        Assert.Throws<ArgumentException>(() => type.ReadableField(published, field));
    }
}
