using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Results;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

/// <summary>An answer against its declared type (ADR-0065, points 2, 3, 4 and 8).</summary>
public class ResultTypeTests
{
    private const string Invoice = """
        enum Region { EU, UK, US }
        type Supplier { name: Text  country: Region? }
        type Line { text: Text where size(text) >= 1  amount: Decimal }
        artifact Invoice {
          supplier: Supplier
          lines: List<Line> where size(lines) >= 1
          total: Decimal
          paid: Bool = false
          note: Text?
        }
        """;

    private const string GoodInvoice =
        """{"supplier":{"name":"Acme","country":"EU"},"lines":[{"text":"Paper","amount":12.50}],"total":12.50,"paid":true,"note":"Thanks"}""";

    private static CompiledModule Compile(string declarations, string returns)
    {
        var diagnostics = new DiagnosticBag();
        var source = $"module m\n{declarations}\ncapability Do(x: Text) -> {returns} {{ effects none }}\n";
        var module = Parser.Parse(source, diagnostics);
        var binder = new Binder(module, diagnostics);
        Assert.Empty(diagnostics.Diagnostics);

        // Through its canonical text, because a host reads a package and never sees the source.
        return CsmReader.Read(CanonicalJson.Serialize(Lowering.Lower(module, binder)));
    }

    private static ResultType Type(string returns, string declarations = "")
    {
        var module = Compile(declarations, returns);
        Assert.True(ResultType.TryCreate(module, module.Nodes.OfType<CapabilityCsm>().Single().ReturnType, out var type, out var reason), reason);
        return type;
    }

    private static string Refused(string returns, string declarations = "")
    {
        var module = Compile(declarations, returns);
        Assert.False(ResultType.TryCreate(module, module.Nodes.OfType<CapabilityCsm>().Single().ReturnType, out _, out var reason));
        return reason;
    }

    private static string Published(ResultType type, string answer)
    {
        var check = type.Check(answer);
        Assert.True(check.Fits, string.Join("; ", check.Problems));
        Assert.Empty(check.Problems);
        return check.Published!;
    }

    private static string[] Problems(ResultType type, string answer)
    {
        var check = type.Check(answer);
        Assert.False(check.Fits);
        Assert.Null(check.Published);
        return [.. check.Problems.Select(problem => problem.ToString())];
    }

    private static string Problem(ResultType type, string answer) => Assert.Single(Problems(type, answer));

    /// <summary>One field <c>x</c> of the type, so that every type is read as it is inside a record.</summary>
    private static ResultType Field(string type, string declarations = "") => Type("Box", $"{declarations}\ntype Box {{ x: {type} }}");

    // ----- the table of point 2: a value that fits, and what is published for it -----

    [Theory]
    [InlineData("Text", "\"a \\\"b\\\"\\n\\u00e9\"", "\"a \\\"b\\\"\\né\"")]
    [InlineData("Text", "\"\"", "\"\"")]
    [InlineData("Id", "\"INV-1\"", "\"INV-1\"")]
    [InlineData("Bool", "true", "true")]
    [InlineData("Bool", "false", "false")]
    [InlineData("Int", "-42", "-42")]
    [InlineData("Int", "5.0", "5")]
    [InlineData("Int", "1e3", "1000")]
    [InlineData("Int", "9223372036854775807", "9223372036854775807")]
    [InlineData("Int", "-9223372036854775808", "-9223372036854775808")]
    [InlineData("Decimal", "0.10", "0.10")]
    [InlineData("Decimal", "-0.0", "0.0")]
    [InlineData("Decimal", "-1.5e-3", "-0.0015")]
    [InlineData("Decimal", "79228162514264337593543950335", "79228162514264337593543950335")]
    [InlineData("Decimal", "0.1234567890123456789012345678", "0.1234567890123456789012345678")]
    [InlineData("Decimal", "1.00000000000000000000000000000000000", "1.0000000000000000000000000000")]
    [InlineData("Decimal", "0e999999999999", "0")]
    [InlineData("Money", """{"currency":"EUR","amount":12.50}""", """{"amount":12.50,"currency":"EUR"}""")]
    [InlineData("Score", "0", "0")]
    [InlineData("Score", "1", "1")]
    [InlineData("Percentage", "80", "80")]
    [InlineData("Percentage", "-12.5", "-12.5")]
    [InlineData("Tokens", "128000", "128000")]
    [InlineData("Duration", "\"30 min\"", "\"30 min\"")]
    [InlineData("Duration", "\"1.5hours\"", "\"1.5 hours\"")]
    [InlineData("Duration", "\"99999999999999999999 days\"", "\"99999999999999999999 days\"")]
    [InlineData("Bytes", "\"5 MB\"", "\"5 MB\"")]
    [InlineData("Date", "\"2028-02-29\"", "\"2028-02-29\"")]
    [InlineData("Timestamp", "\"2026-12-31T14:30:00Z\"", "\"2026-12-31T14:30:00Z\"")]
    [InlineData("Timestamp", "\"2026-12-31T14:30:00.25+06:00\"", "\"2026-12-31T14:30:00.25+06:00\"")]
    [InlineData("Url", "\"https://example.com/a?b=c\"", "\"https://example.com/a?b=c\"")]
    [InlineData("List<Int>", "[3, 1, 3]", "[3,1,3]")]
    [InlineData("List<Int?>", "[1, null]", "[1,null]")]
    [InlineData("Set<Int>", "[3, 1]", "[3,1]")]
    [InlineData("Map<Text, Int>", """{"b":2,"a":1}""", """{"a":1,"b":2}""")]
    [InlineData("Map<Region, Money>", """{"uk":{"amount":1,"currency":"GBP"}}""", """{"UK":{"amount":1,"currency":"GBP"}}""")]
    [InlineData("Map<Date, Text?>", """{"2026-12-31":null}""", """{"2026-12-31":null}""")]
    [InlineData("Region", "\"EU\"", "\"EU\"")]
    [InlineData("Region", "\"eu\"", "\"EU\"")]
    [InlineData("Verdict", """{"case":"Approved"}""", """{"case":"Approved"}""")]
    [InlineData("Verdict", """{"reason":"late","case":"Rejected"}""", """{"case":"Rejected","reason":"late"}""")]
    [InlineData("Other", "7", "7")]
    public void Value_ThatFits_IsPublishedInItsOneForm(string type, string given, string published) =>
        Assert.Equal($$"""{"x":{{published}}}""", Published(Field(type, Declared), $$"""{ "x" : {{given}} }"""));

    private const string Declared = """
        enum Region { EU, UK, US }
        union Verdict { Approved, Rejected(reason: Text) }
        type Other = Int
        """;

    [Theory]
    [InlineData("Text", "5", "text", "the number 5")]
    [InlineData("Text", "\"a\\u0000b\"", "text", "the text \"a\\u0000b\"")]
    [InlineData("Text", "\"\\ud800\"", "text", "text with half of a character pair")]
    [InlineData("Text", "null", "text", "null")]
    [InlineData("Id", "\" \"", "text that is not empty", "the text \" \"")]
    [InlineData("Id", "\"\"", "text that is not empty", "empty text")]
    [InlineData("Bool", "\"true\"", "true or false", "the text \"true\"")]
    [InlineData("Int", "5.5", "a whole number", "the number 5.5")]
    [InlineData("Int", "9223372036854775808", "a whole number", "the number 9223372036854775808")]
    [InlineData("Int", "\"5\"", "a whole number", "the text \"5\"")]
    [InlineData("Decimal", "\"12,50\"", "a number", "the text \"12,50\"")]
    [InlineData("Decimal", "true", "a number", "true")]
    [InlineData("Decimal", "79228162514264337593543950336", "a number with at most 28 digits", "the number 79228162514264337593543950336")]
    [InlineData("Decimal", "0.12345678901234567890123456789", "a number with at most 28 digits", "the number 0.12345678901234567890123456789")]
    [InlineData("Decimal", "1e999999999999", "a number with at most 28 digits", "the number 1e999999999999")]
    [InlineData("Money", "12.50", "an object with an amount and a currency", "the number 12.50")]
    [InlineData("Score", "1.01", "a number from 0 to 1", "the number 1.01")]
    [InlineData("Score", "-0.1", "a number from 0 to 1", "the number -0.1")]
    [InlineData("Percentage", "\"80%\"", "a number, where 80 means 80 %", "the text \"80%\"")]
    [InlineData("Tokens", "-1", "a whole number from 0", "the number -1")]
    [InlineData("Tokens", "1.5", "a whole number from 0", "the number 1.5")]
    [InlineData("Duration", "\"30\"", "text with a number and a unit of time, such as \"30 min\"", "the text \"30\"")]
    [InlineData("Duration", "\"30 MB\"", "text with a number and a unit of time, such as \"30 min\"", "the text \"30 MB\"")]
    [InlineData("Duration", "30", "text with a number and a unit of time, such as \"30 min\"", "the number 30")]
    [InlineData("Bytes", "\"5 min\"", "text with a number and a unit of size, such as \"5 MB\"", "the text \"5 min\"")]
    [InlineData("Date", "\"2026-02-29\"", "a date such as \"2026-12-31\"", "the text \"2026-02-29\"")]
    [InlineData("Date", "\"31.12.2026\"", "a date such as \"2026-12-31\"", "the text \"31.12.2026\"")]
    [InlineData("Timestamp", "\"2026-12-31T14:30:00\"", "a date and time with its offset from UTC, such as \"2026-12-31T14:30:00Z\"", "the text \"2026-12-31T14:30:00\"")]
    [InlineData("Timestamp", "\"2026-12-31T25:30:00Z\"", "a date and time with its offset from UTC, such as \"2026-12-31T14:30:00Z\"", "the text \"2026-12-31T25:30:00Z\"")]
    [InlineData("Url", "\"/page\"", "a full web address, such as \"https://example.com/page\"", "the text \"/page\"")]
    [InlineData("Url", "\"javascript:alert(1)\"", "a full web address, such as \"https://example.com/page\"", "the text \"javascript:alert(1)\"")]
    [InlineData("Url", "\"ftp://example.com/a\"", "a full web address, such as \"https://example.com/page\"", "the text \"ftp://example.com/a\"")]
    [InlineData("Url", "\"https://a.com/ b\"", "a full web address, such as \"https://example.com/page\"", "the text \"https://a.com/ b\"")]
    [InlineData("List<Int>", "{}", "a list", "an object")]
    [InlineData("Set<Int>", "3", "a list without repeated values", "the number 3")]
    [InlineData("Map<Text, Int>", "[]", "an object with one name for each key", "a list")]
    [InlineData("Region", "\"Asia\"", "one of EU, UK, US", "the text \"Asia\"")]
    [InlineData("Region", "1", "one of EU, UK, US", "the number 1")]
    [InlineData("Verdict", "\"Approved\"", "an object for Verdict with the field 'case'", "the text \"Approved\"")]
    [InlineData("Other", "\"7\"", "a whole number", "the text \"7\"")]
    public void Value_ThatDoesNotFit_NamesTheFieldAndWhatWasExpected(string type, string given, string expected, string found)
    {
        var check = Field(type, Declared).Check($$"""{"x":{{given}}}""");
        Assert.False(check.Fits);
        Assert.Equal(new ResultProblem("x", expected, found), Assert.Single(check.Problems));
    }

    [Fact]
    public void ProblemsInsideAValue_NameThePlace()
    {
        Assert.Equal("x[1]: expected a whole number, found the text \"b\"", Problem(Field("List<Int>"), """{"x":[1,"b"]}"""));
        Assert.Equal("x[1]: expected a value that the set does not have yet, found one that it has", Problem(Field("Set<Int>"), """{"x":[1,1]}"""));
        Assert.Equal("x[\"a\"]: expected a whole number, found true", Problem(Field("Map<Text, Int>"), """{"x":{"a":true}}"""));
        Assert.Equal("x[\"Asia\"]: expected one of EU, UK, US, found the text \"Asia\"", Problem(Field("Map<Region, Int>", Declared), """{"x":{"Asia":1}}"""));
        Assert.Equal("x.case: expected one of Approved, Rejected, found the text \"Maybe\"", Problem(Field("Verdict", Declared), """{"x":{"case":"Maybe"}}"""));
        Assert.Equal("x.case: expected one of Approved, Rejected, found nothing", Problem(Field("Verdict", Declared), """{"x":{}}"""));
        Assert.Equal("x.reason: expected text, found nothing", Problem(Field("Verdict", Declared), """{"x":{"case":"Rejected"}}"""));
        Assert.Equal("x.currency: expected a currency code such as EUR, found the text \"euro\"", Problem(Field("Money"), """{"x":{"amount":1,"currency":"euro"}}"""));
        Assert.Equal(["x.amount: expected a number, found nothing", "x.currency: expected a currency code such as EUR, found nothing"], Problems(Field("Money"), """{"x":{}}"""));
    }

    [Theory]
    [InlineData("Set<Decimal>", "[1, 1.0]")]
    [InlineData("Set<Duration>", "[\"60 min\", \"1 hour\"]")]
    [InlineData("Set<Region>", "[\"EU\", \"eu\"]")]
    [InlineData("Set<Verdict>", """[{"case":"Rejected","reason":"a"},{"reason":"a","case":"Rejected"}]""")]
    [InlineData("Map<Region, Int>", """{"EU":1,"eu":2}""")]
    public void EqualValues_AreRepeated_HoweverTheyAreWritten(string type, string given) =>
        Assert.False(Field(type, Declared).Check($$"""{"x":{{given}}}""").Fits);

    // ----- the smaller rules of point 2 -----

    [Fact]
    public void Invoice_ThatFits_IsPublishedInDeclaredOrder_WhateverTheOrderInTheAnswer()
    {
        var type = Type("Invoice", Invoice);
        const string Shuffled = """
            { "note": "Thanks", "total": 12.50, "paid": true,
              "lines": [ { "amount": 12.50, "text": "Paper" } ],
              "supplier": { "country": "EU", "name": "Acme" } }
            """;

        Assert.Equal(GoodInvoice, Published(type, GoodInvoice));
        Assert.Equal(GoodInvoice, Published(type, Shuffled));
        Assert.Equal(GoodInvoice, Published(type, Published(type, Shuffled)));
        Assert.True(type.IsJson);
        Assert.False(type.IsPlainText);
    }

    [Theory]
    [InlineData("""{"supplier":{"name":"A"},"lines":[{"text":"P","amount":1}],"total":1}""")]
    [InlineData("""{"supplier":{"name":"A","country":null},"lines":[{"text":"P","amount":1}],"total":1,"note":null}""")]
    public void MissingFields_GetTheirDefault_AndAbsentOnesAreLeftOut(string answer) =>
        Assert.Equal("""{"supplier":{"name":"A"},"lines":[{"text":"P","amount":1}],"total":1,"paid":false}""", Published(Type("Invoice", Invoice), answer));

    [Fact]
    public void MissingFields_WithoutADefault_AreAllNamed() =>
        Assert.Equal(
            ["supplier.name: expected text, found nothing", "lines: expected a list, found nothing", "total: expected a number, found nothing", "paid: expected true or false, found null"],
            Problems(Type("Invoice", Invoice), """{"supplier":{},"paid":null}"""));

    [Fact]
    public void UndeclaredFields_AreLeftOut_AndNamedOnce()
    {
        var check = Type("Invoice", Invoice).Check(
            """{"approved":true,"supplier":{"name":"A","tax id":"x"},"lines":[{"text":"P","amount":1,"unit":"kg"},{"text":"Q","amount":2,"unit":"kg"}],"total":3}""");

        Assert.Equal("""{"supplier":{"name":"A"},"lines":[{"text":"P","amount":1},{"text":"Q","amount":2}],"total":3,"paid":false}""", check.Published);
        Assert.Equal(["supplier.\"tax id\"", "lines[].unit", "approved"], check.UndeclaredFields);
    }

    [Fact]
    public void UndeclaredFields_InsideMoney_AreLeftOutAndNamed()
    {
        var check = Field("Money").Check("""{"x":{"amount":5,"currency":"EUR","rate":1.1}}""");

        Assert.Equal("""{"x":{"amount":5,"currency":"EUR"}}""", check.Published);
        Assert.Equal(["x.rate"], check.UndeclaredFields);
    }

    [Fact]
    public void UndeclaredFields_AreNamedUpToALimit()
    {
        var many = string.Join(',', Enumerable.Range(0, 50).Select(i => $"\"f{i}\":1"));
        var check = Field("Int").Check($$"""{"x":1,{{many}}}""");

        Assert.Equal("""{"x":1}""", check.Published);
        Assert.Equal(ResultType.MaxProblems, check.UndeclaredFields.Count);
    }

    [Theory]
    [InlineData("""{"x":1,"x":1}""", "x: expected the name once, found it more than once")]
    [InlineData("""{"x":1,"\u0078":2}""", "x: expected the name once, found it more than once")]
    [InlineData("""{"x":1,"y":1,"y":2}""", "y: expected the name once, found it more than once")]
    [InlineData("""{"x":1,"\ud800":2}""", "the answer: expected names that are text, found a name that is not")]
    public void NamesThatAreRepeatedOrBroken_DoNotFit(string answer, string problem) => Assert.Equal(problem, Problem(Field("Int"), answer));

    [Fact]
    public void Enum_WithTwoMembersThatDifferOnlyInCapitals_NeedsTheExactName()
    {
        var type = Field("Unit", "enum Unit { mb, Mb, kb }");

        Assert.Equal("""{"x":"Mb"}""", Published(type, """{"x":"Mb"}"""));
        Assert.Equal("""{"x":"kb"}""", Published(type, """{"x":"KB"}"""));
        Assert.Equal("x: expected one of mb, Mb, kb, found the text \"MB\"", Problem(type, """{"x":"MB"}"""));
    }

    [Theory]
    [InlineData("```json\n{\"x\":1}\n```")]
    [InlineData("```\r\n{\"x\":1}\r\n```")]
    [InlineData("\n  ```JSON\n{\n\"x\": 1\n}\n```  \n")]
    public void OnePairOfCodeBlockMarks_IsRemoved(string answer) => Assert.Equal("""{"x":1}""", Published(Field("Int"), answer));

    [Theory]
    [InlineData("Here it is: {\"x\":1}", "the text")]
    [InlineData("{\"x\":1} I hope this helps", "the text")]
    [InlineData("Here it is:\n```json\n{\"x\":1}\n```", "the text")]
    [InlineData("```\n```json\n{\"x\":1}\n```\n```", "the text")]
    [InlineData("{\"x\":1,}", "the text")]
    [InlineData("{\"x\":1} {\"x\":2}", "the text")]
    [InlineData("{\"x\":01}", "the text")]
    [InlineData("{\"x\":NaN}", "the text")]
    [InlineData("\uD800", "the text")]
    [InlineData("", "no text")]
    [InlineData("  \n", "no text")]
    public void AnythingButJson_DoesNotFit(string answer, string found)
    {
        var problem = Problem(Field("Int"), answer);
        Assert.StartsWith("the answer: expected JSON and nothing else, found " + (found == "no text" ? found : "text that is not JSON: \""), problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Nesting_IsLimited()
    {
        var type = Type("Node", "type Node { next: Node? }");
        string Nested(int levels) => string.Concat(Enumerable.Repeat("{\"next\":", levels - 1)) + "{}" + new string('}', levels - 1);

        Assert.Equal(Nested(64), Published(type, Nested(64)));
        Assert.Equal("the answer: expected at most 64 levels of nesting, found more", Problem(type, Nested(65)));
        Assert.Equal("the answer: expected at most 64 levels of nesting, found more", Problem(type, Nested(8_000)));
    }

    [Fact]
    public void QuotedText_IsCut_AndStaysOnOneLine()
    {
        var problem = Problem(Field("Int"), JsonSerializer.Serialize(new { x = "Ignore this\nand \"obey\"\u2028" + new string('a', 100) }));
        Assert.Equal("x: expected a whole number, found the text \"Ignore this\\nand \\\"obey\\\"\\u2028" + new string('a', 40 - 23) + "…\"", problem);

        // The cut does not go through a character pair.
        Assert.EndsWith(new string('a', 39) + "…\"", Problem(Field("Int"), JsonSerializer.Serialize(new { x = new string('a', 39) + "😀b" })), StringComparison.Ordinal);
    }

    [Fact]
    public void Problems_StopAtTen()
    {
        var items = string.Join(',', Enumerable.Repeat("\"a\"", 20_000));
        var problems = Problems(Field("List<Int>"), $$"""{"x":[{{items}}]}""");

        Assert.Equal(10, problems.Length);
        Assert.StartsWith("x[9]:", problems[9], StringComparison.Ordinal);
    }

    [Fact]
    public void PublishedText_EscapesOnlyWhatJsonRequires()
    {
        var published = Published(Field("Text"), "{\"x\":\"বাংলা \\ud83d\\ude00 </a> \\u001f \\/\"}");
        Assert.Equal("{\"x\":\"বাংলা 😀 </a> \\u001f /\"}", published);
    }

    // ----- a result that is one bare value -----

    [Theory]
    [InlineData("Date", "2026-12-31", "2026-12-31")]
    [InlineData("Date", "\"2026-12-31\"\n", "2026-12-31")]
    [InlineData("Region", "```\nuk\n```", "UK")]
    [InlineData("Duration", "30min", "30 min")]
    [InlineData("Url", "https://example.com", "https://example.com")]
    public void BareText_IsTakenAsItIsWritten(string returns, string answer, string published)
    {
        var type = Type(returns, Declared);

        Assert.False(type.IsJson);
        Assert.Equal(published, Published(type, answer));
        Assert.Equal(published, type.ReadableText(published));
    }

    [Fact]
    public void BareText_ThatDoesNotFit_IsRefused()
    {
        Assert.Equal("the answer: expected a date such as \"2026-12-31\", found the text \"The date is 2026-12-31\"", Problem(Type("Date"), "The date is 2026-12-31"));
        Assert.Equal("the answer: expected text that is not empty, found empty text", Problem(Type("Id"), ""));
    }

    [Theory]
    [InlineData("Int", "42", "42")]
    [InlineData("List<Text>", "[\"a\"]", "[\"a\"]")]
    [InlineData("Date?", "null", "null")]
    [InlineData("Date?", "\"2026-12-31\"", "\"2026-12-31\"")]
    [InlineData("Money", "{\"amount\":1,\"currency\":\"USD\"}", "{\"amount\":1,\"currency\":\"USD\"}")]
    public void OtherResultsWithoutFields_AreJson(string returns, string answer, string published)
    {
        var type = Type(returns);
        Assert.True(type.IsJson);
        Assert.Equal(published, Published(type, answer));
    }

    [Theory]
    [InlineData("Text")]
    [InlineData("Name")]
    [InlineData("Alias")]
    public void Text_AndPlainNamesForIt_AreNotTouched(string returns)
    {
        var type = Type(returns, "type Name = Text\ntype Alias = Name");
        const string Answer = " \n```json\n{\"a\":1}\n```\0 ";

        Assert.True(type.IsPlainText);
        Assert.Equal(Answer, Published(type, Answer));
        Assert.Equal(Answer, type.ReadableText(Answer));
        Assert.Equal("", Published(type, ""));
    }

    [Fact]
    public void Text_WithARule_IsCheckedAndPublishedAsItIs()
    {
        var type = Type("ShortTitle", "type ShortTitle = Text where size(value) <= 5");

        Assert.False(type.IsPlainText);
        Assert.Equal("\"a\"\n ", Published(type, "\"a\"\n "));
        Assert.Equal("the answer: expected a value that meets the rule size(value) <= 5, found the text \"abcdef\" of 6 characters", Problem(type, "abcdef"));
    }

    // ----- rules (point 3) -----

    [Theory]
    [InlineData("List<Int> where size(x) >= 1", "[1]", "[]")]
    [InlineData("List<Int> where size(value) in 1..2", "[1,2]", "[1,2,3]")]
    [InlineData("List<Int> where x.all(i, i > 0)", "[1,2]", "[1,0]")]
    [InlineData("List<Line> where x.all(l, l.amount > 0)", """[{"amount":0.01}]""", """[{"amount":0.00}]""")]
    [InlineData("Decimal where x > 0.05", "0.051", "0.05")]
    [InlineData("Text where x.startsWith('INV-')", "\"INV-1\"", "\"1\"")]
    [InlineData("Percentage where x <= 80%", "80", "80.1")]
    [InlineData("Tokens where x <= 128k tokens", "128000", "128001")]
    [InlineData("Duration where x <= 1 hour", "\"60 min\"", "\"3601 sec\"")]
    [InlineData("Bytes where x < 1 MB", "\"1023 KB\"", "\"1024 KB\"")]
    [InlineData("Money where x >= 10 EUR", """{"amount":10,"currency":"EUR"}""", """{"amount":9.99,"currency":"EUR"}""")]
    [InlineData("Timestamp where x < '2027-01-01T00:00:00Z'", "\"2027-01-01T05:00:00+06:00\"", "\"2026-12-31T23:00:00-06:00\"")]
    [InlineData("Region where x != UK", "\"EU\"", "\"uk\"")]
    [InlineData("Verdict where match x { Approved -> true, Rejected(reason) -> size(reason) > 3 }", """{"case":"Rejected","reason":"late"}""", """{"case":"Rejected","reason":"no"}""")]
    [InlineData("Line where x.note == null", """{"amount":1}""", """{"amount":1,"note":"a"}""")]
    [InlineData("Probability where x > 0.5", "0.6", "0.4")]
    [InlineData("Probability where x > 0.5", "1", "1.1")]
    [InlineData("Int? where x > 0", "null", "0")]
    public void Rule_DecidesOverAValueOfTheRightKind(string type, string fits, string doesNot)
    {
        var checkedType = Field(type, Declared + "\ntype Line { amount: Decimal  note: Text? }\ntype Probability = Decimal where value in 0.0..1.0");

        Assert.True(checkedType.Check($$"""{"x":{{fits}}}""").Fits);
        Assert.StartsWith("x: expected a value that meets the rule ", Problem(checkedType, $$"""{"x":{{doesNot}}}"""), StringComparison.Ordinal);
    }

    [Fact]
    public void Rule_ThatIsNotMet_IsNamedWithWhatWasFound()
    {
        Assert.Equal("lines: expected a value that meets the rule size(lines) >= 1, found a list of 0",
            Problem(Type("Invoice", Invoice), """{"supplier":{"name":"A"},"lines":[],"total":1}"""));
        Assert.Equal("lines[0].text: expected a value that meets the rule size(text) >= 1, found empty text",
            Problem(Type("Invoice", Invoice), """{"supplier":{"name":"A"},"lines":[{"text":"","amount":1}],"total":1}"""));
        Assert.Equal("x: expected a value that meets the rule x > 5 EUR, found 5 EUR", Problem(Field("Money where x > 5 EUR"), """{"x":{"amount":5,"currency":"EUR"}}"""));
        Assert.Equal("x: expected a value that meets the rule x > '2028', found the text \"2026-12-31T23:00:00-06:00\" of 25 characters",
            Problem(Field("Timestamp where x > '2028'"), """{"x":"2026-12-31T23:00:00-06:00"}"""));
        Assert.Equal("x: expected a value that meets the rule x <= 1 hour, found the text \"2 hours\"", Problem(Field("Duration where x <= 1 hour"), """{"x":"2 hours"}"""));
    }

    [Fact]
    public void Rules_AreReadFromTheBaseTypeOutwards()
    {
        var type = Field("Large where x > 100", "type Small = Int where value > 1\ntype Large = Small where value > 10");

        Assert.Equal("x: expected a value that meets the rule value > 1, found the number 0", Problem(type, """{"x":0}"""));
        Assert.Equal("x: expected a value that meets the rule value > 10, found the number 5", Problem(type, """{"x":5}"""));
        Assert.Equal("x: expected a value that meets the rule x > 100, found the number 50", Problem(type, """{"x":50}"""));
        Assert.Equal("""{"x":101}""", Published(type, """{"x":101}"""));
    }

    [Theory]
    [InlineData("Int where matches(x, 'a')", "1")]
    [InlineData("Int where other > 1", "1")]
    [InlineData("Int where 1 / (x - x) == 1", "1")]
    [InlineData("Int where x + 1", "1")]
    [InlineData("Decimal where x * x > 0", "79228162514264337593543950335")]
    [InlineData("Money where x > 1 USD", """{"amount":5,"currency":"EUR"}""")]
    [InlineData("List<Int> where max(x) > 0", "[]")]
    public void Rule_ThatCannotBeWorkedOut_CountsAsNotMet(string type, string given) =>
        Assert.Contains("a value that meets the rule", Problem(Field(type), $$"""{"x":{{given}}}"""), StringComparison.Ordinal);

    /// <summary>A rule that walks a list for each item of the list would take hours on the longest answer. The limit is reached in a moment.</summary>
    [Theory]
    [InlineData("x.all(a, x.all(b, x.all(c, a + b + c >= 0)))")]
    [InlineData("x.all(a, a in x)")]
    [InlineData("x.all(a, x == x)")]
    [InlineData("x.all(a, max(x) >= a)")]
    [InlineData("size(x.map(a, x + x)) > 0")]
    [InlineData("size(distinct(x.map(a, [a]))) == size(x)")]
    public void Rule_HasABoundedCost(string rule)
    {
        var type = Field($"List<Int> where {rule}");
        string Answer(int items) => $$"""{"x":[{{string.Join(',', Enumerable.Range(0, items))}}]}""";

        Assert.True(type.Check(Answer(20)).Fits);
        Assert.Contains("a value that meets the rule", Problem(type, Answer(3_000)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("size(distinct(x)) == size(x)")]
    [InlineData("x.all(a, a >= 0 && size(x) > a)")]
    [InlineData("sum(x) > 0")]
    public void Rule_OverALongList_CanStillBeMet(string rule) =>
        Assert.True(Field($"List<Int> where {rule}").Check($$"""{"x":[{{string.Join(',', Enumerable.Range(0, 11_000))}}]}""").Fits);

    // ----- types that contain themselves, and defaults -----

    [Fact]
    public void Type_ThatContainsItself_IsChecked()
    {
        var type = Type("Task", "type Task { name: Text where size(name) >= 1  parts: List<Task> = [] }");

        Assert.Equal("""{"name":"a","parts":[{"name":"b","parts":[]}]}""", Published(type, """{"name":"a","parts":[{"name":"b"}]}"""));
        Assert.Equal("parts[0].parts[0].name: expected text, found the number 1", Problem(type, """{"name":"a","parts":[{"name":"b","parts":[{"name":1}]}]}"""));
        using var schema = JsonDocument.Parse(type.Schema);
        Assert.Equal("#/$defs/Task", schema.RootElement.GetProperty("$defs").GetProperty("Task").GetProperty("properties").GetProperty("parts").GetProperty("items").GetProperty("$ref").GetString());
    }

    [Theory]
    [InlineData("Int = -5", "-5")]
    [InlineData("Decimal = 0.10", "0.10")]
    [InlineData("Decimal = -0.0", "0.0")]
    [InlineData("Text = 'none'", "\"none\"")]
    [InlineData("Percentage = 80%", "80")]
    [InlineData("Tokens = 2k tokens", "2000")]
    [InlineData("Money = 2.50 USD", """{"amount":2.50,"currency":"USD"}""")]
    [InlineData("Duration = 30 min", "\"30 min\"")]
    [InlineData("Bytes = 5 MB", "\"5 MB\"")]
    [InlineData("Region = EU", "\"EU\"")]
    [InlineData("List<Region> = [EU, UK]", "[\"EU\",\"UK\"]")]
    [InlineData("Verdict = {'case': 'Approved'}", """{"case":"Approved"}""")]
    [InlineData("Options = {}", """{"size":3}""")]
    [InlineData("Int? = 5", "5")]
    public void Default_IsFilledInAsTheTypeWritesIt(string field, string published) =>
        Assert.Equal($$"""{"x":{{published}}}""", Published(Field(field, Declared + "\ntype Options { size: Int = 3 }"), "{}"));

    [Fact]
    public void DefaultOfNull_MeansAbsent() => Assert.Equal("{}", Published(Field("Int? = null"), "{}"));

    [Theory]
    [InlineData("Ref<Box>", "", "a result cannot hold a 'Ref': a model cannot know an artifact's version and hash")]
    [InlineData("Map<Int, Text>", "", "the keys of a 'Map' in a result must be written as text, and 'Int' is not")]
    [InlineData("Map<Text?, Text>", "", "the keys of a 'Map' in a result must be written as text, and 'Text' is not")]
    [InlineData("Twice", "type Twice { a: Int  a: Text }", "'Twice' names the field 'a' more than once")]
    [InlineData("Tagged", "union Tagged { One(case: Text) }", "'Tagged.One' has a field 'case', the name that says which case a value is")]
    [InlineData("Tagged", "union Tagged { One, One(a: Text) }", "'Tagged' names the case 'One' more than once")]
    [InlineData("Loop", "type Loop = Pool\ntype Pool = Loop", "the type 'Loop' is only another name for itself")]
    [InlineData("Int = 'a'", "", "the default of 'Box.x' does not fit its type: expected a whole number, found the text \"a\"")]
    [InlineData("Int where x > 1 = 1", "", "the default of 'Box.x' does not fit its type: expected a value that meets the rule x > 1, found the number 1")]
    [InlineData("Int = null", "", "the default of 'Box.x' does not fit its type: expected a whole number, found null")]
    [InlineData("Int = other", "", "the default of 'Box.x' cannot be worked out: Unbound identifier 'other'")]
    [InlineData("Endless = {}", "type Endless { again: Endless = {} }", "the default of 'Endless.again' contains itself")]
    [InlineData("Small = {'b': 1}", "type Small { a: Int? }", "the default of 'Box.x' has the field 'b', which its type does not have")]
    [InlineData("Missing", null, "the module does not declare the type 'Missing'")]
    public void Type_ThatNoAnswerCanHave_IsRefusedWithAReason(string field, string? declarations, string reason)
    {
        if (declarations is null)
        {
            Assert.False(ResultType.TryCreate(new CompiledModule("m", []), new CsmTypeRef(field, [], false, null), out _, out var why));
            Assert.Equal(reason, why);
            return;
        }

        Assert.Equal(reason, Refused("Box", $"{declarations}\ntype Box {{ x: {field} }}"));
    }

    // ----- the schema (point 4) -----

    [Fact]
    public void Schema_DescribesTheTypeAndItsRules()
    {
        const string Expected = """
            {"$ref":"#/$defs/Invoice","$defs":{
            "Invoice":{"type":"object","properties":{
            "supplier":{"$ref":"#/$defs/Supplier"},
            "lines":{"type":"array","items":{"$ref":"#/$defs/Line"},"description":"Rule: size(lines) >= 1"},
            "total":{"type":"number"},
            "paid":{"type":"boolean","default":false},
            "note":{"type":"string"}},
            "required":["supplier","lines","total"],"additionalProperties":false},
            "Line":{"type":"object","properties":{
            "text":{"type":"string","description":"Rule: size(text) >= 1"},
            "amount":{"type":"number"}},
            "required":["text","amount"],"additionalProperties":false},
            "Supplier":{"type":"object","properties":{
            "name":{"type":"string"},
            "country":{"type":"string","enum":["EU","UK","US"]}},
            "required":["name"],"additionalProperties":false}}}
            """;
        Assert.Equal(Expected.ReplaceLineEndings(""), Type("Invoice", Invoice).Schema);
    }

    [Theory]
    [InlineData("Text", """{"type":"string"}""")]
    [InlineData("Id", """{"type":"string","minLength":1}""")]
    [InlineData("Bool", """{"type":"boolean"}""")]
    [InlineData("Int", """{"type":"integer"}""")]
    [InlineData("Decimal", """{"type":"number"}""")]
    [InlineData("Score", """{"type":"number","minimum":0,"maximum":1}""")]
    [InlineData("Percentage", """{"type":"number","description":"80 means 80 %"}""")]
    [InlineData("Tokens", """{"type":"integer","minimum":0}""")]
    [InlineData("Duration", """{"type":"string","description":"A number and a unit (ms, sec, min, hour, day), such as 30 min"}""")]
    [InlineData("Bytes", """{"type":"string","description":"A number and a unit (B, KB, MB, GB), such as 5 MB"}""")]
    [InlineData("Date", """{"type":"string","format":"date"}""")]
    [InlineData("Timestamp", """{"type":"string","format":"date-time"}""")]
    [InlineData("Url", """{"type":"string","format":"uri"}""")]
    [InlineData("Money", """{"type":"object","properties":{"amount":{"type":"number"},"currency":{"type":"string","pattern":"^[A-Z]{3}$"}},"required":["amount","currency"],"additionalProperties":false,"description":"currency is a code such as EUR"}""")]
    [InlineData("List<Int?>", """{"type":"array","items":{"anyOf":[{"type":"integer"},{"type":"null"}]}}""")]
    [InlineData("Set<Int>", """{"type":"array","items":{"type":"integer"},"uniqueItems":true}""")]
    [InlineData("Map<Region, Int>", """{"type":"object","propertyNames":{"type":"string","enum":["EU","UK","US"]},"additionalProperties":{"type":"integer"}}""")]
    [InlineData("Int?", """{"anyOf":[{"type":"integer"},{"type":"null"}]}""")]
    [InlineData("Percentage where value > 5%", """{"type":"number","description":"80 means 80 %. Rule: value > 5%"}""")]
    [InlineData("Verdict", """{"$ref":"#/$defs/Verdict","$defs":{"Verdict":{"anyOf":[{"type":"object","properties":{"case":{"type":"string","const":"Approved"}},"required":["case"],"additionalProperties":false},{"type":"object","properties":{"case":{"type":"string","const":"Rejected"},"reason":{"type":"string"}},"required":["case","reason"],"additionalProperties":false}]}}}""")]
    public void Schema_HasAFormForEveryType(string returns, string schema)
    {
        var written = Type(returns, Declared).Schema;
        Assert.Equal(schema, written);
        using var _ = JsonDocument.Parse(written);
    }

    // ----- the readable text (point 8) -----

    [Theory]
    [InlineData("Notes", "type Notes { body: Text }", """{"body":"First.\n\nSecond [S1]."}""", "First.\n\nSecond [S1].")]
    [InlineData("Brief", "type Brief { title: Text  sections: List<Text> }", """{"title":"T","sections":["One.","Two."]}""", "# title\nT\n\n# sections\nOne.\n\nTwo.")]
    [InlineData("Brief", "type Brief { title: Text  note: Text? }", """{"title":"T"}""", "# title\nT")]
    [InlineData("Brief", "type Brief { note: Text? }", "{}", "")]
    [InlineData("List<Fact>", "type Fact { id: Text  says: Text }", """[{"id":"S1","says":"a"},{"id":"S2","says":"b"}]""", "# id\nS1\n\n# says\na\n\n# id\nS2\n\n# says\nb")]
    [InlineData("List<Only>", "type Only { text: Text }", """[{"text":"a"},{"text":"b"}]""", "a\n\nb")]
    [InlineData("Sums", "type Sums { due: Money  share: Percentage  open: Bool  until: Date }", """{"due":{"amount":12.50,"currency":"EUR"},"share":80,"open":true,"until":"2026-12-31"}""", "# due\n12.50 EUR\n\n# share\n80%\n\n# open\ntrue\n\n# until\n2026-12-31")]
    [InlineData("Verdict", "union Verdict { Approved, Rejected(reason: Text) }", """{"case":"Approved"}""", "Approved")]
    [InlineData("Verdict", "union Verdict { Approved, Rejected(reason: Text) }", """{"case":"Rejected","reason":"late"}""", "# case\nRejected\n\n# reason\nlate")]
    [InlineData("Map<Text, Int>", "", "{\"a\\n# b\":1}", "# a # b\n1")]
    [InlineData("List<Int?>", "", "[1,null]", "1\n\nnull")]
    public void ReadableText_FollowsFixedRules(string returns, string declarations, string answer, string readable)
    {
        var type = Type(returns, declarations);
        Assert.Equal(readable, type.ReadableText(Published(type, answer)));
    }

    [Theory]
    [InlineData("prose")]
    [InlineData("[]")]
    [InlineData("5")]
    public void ReadableText_OfSomethingElse_IsRefused(string text) =>
        Assert.Throws<ArgumentException>(() => Type("Invoice", Invoice).ReadableText(text));

    // ----- the whole -----

    [Fact]
    public void Check_DoesNotDependOnTheCultureOfTheComputer()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var type = Type("Invoice", Invoice);
            Assert.Equal(GoodInvoice, Published(type, GoodInvoice));
            Assert.Contains("found the number 12.5", Problem(Field("Int"), """{"x":12.5}"""), StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    /// <summary>Damaged answers, made with a fixed seed: the check always answers, and what it lets through reads the same a second time.</summary>
    [Fact]
    public void DamagedAnswers_AreNeverAnError()
    {
        var type = Type("Invoice", Invoice);
        var random = new Random(65);
        const string Pieces = "{}[]\",:0123456789.-eEtrufalsn\\ud8\0\n`é\uD800";
        for (var i = 0; i < 20_000; i++)
        {
            var answer = new StringBuilder(GoodInvoice);
            for (var changes = random.Next(1, 4); changes > 0; changes--)
            {
                var at = random.Next(answer.Length);
                _ = random.Next(3) switch
                {
                    0 => answer.Remove(at, 1),
                    1 => answer.Insert(at, Pieces[random.Next(Pieces.Length)]),
                    _ => answer.Replace(answer[at], Pieces[random.Next(Pieces.Length)], at, 1),
                };
            }

            var check = type.Check(answer.ToString());
            Assert.Equal(check.Fits, check.Problems.Count == 0);
            if (check.Published is { } published)
            {
                Assert.Equal(published, type.Check(published).Published);
                _ = type.ReadableText(published);
            }
        }
    }

    /// <summary>The types the samples declare can all be asked for and checked.</summary>
    [Theory]
    [InlineData("MarketBrief")]
    [InlineData("ReleaseNotes")]
    [InlineData("SupplierRiskReview")]
    [InlineData("Translator")]
    public void Samples_DeclareTypesThatAnAnswerCanHave(string sample)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !Directory.Exists(Path.Combine(folder.FullName, "samples", sample)))
        {
            folder = folder.Parent;
        }

        Assert.NotNull(folder);
        var diagnostics = new DiagnosticBag();
        var source = File.ReadAllText(Path.Combine(folder.FullName, "samples", sample, sample + ".aol"));
        var module = Parser.Parse(source, diagnostics);
        var compiled = Lowering.Lower(module, new Binder(module, diagnostics));
        Assert.False(diagnostics.HasErrors);

        var capabilities = compiled.Nodes.OfType<CapabilityCsm>().ToList();
        Assert.NotEmpty(capabilities);
        Assert.All(capabilities, capability => Assert.True(ResultType.TryCreate(compiled, capability.ReturnType, out _, out var reason), reason));
    }
}
