using System.Text.RegularExpressions;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;
using Xunit;

namespace AgentOS.Language.Tests;

/// <summary>
/// Keeps docs/language/aol-reference.md in step with the compiler (AOS-REQ-AOL-REFERENCE):
/// the keyword table lists exactly the lexer's keywords with the parser's use of each, the
/// appendix names every lexing and parsing method and every grammar rule, and every complete
/// example compiles the way <c>aos check</c> compiles a file.
/// </summary>
public class LanguageReferenceTests
{
    private static readonly string Root = FindRepositoryRoot();
    private static readonly string Reference = File.ReadAllText(Path.Combine(Root, "docs", "language", "aol-reference.md")).ReplaceLineEndings("\n");

    [Fact]
    public void The_keyword_table_lists_exactly_the_lexers_keywords()
    {
        var table = KeywordTable().Select(row => row.Word).ToList();
        var lexer = LexerKeywords().Keys.ToList();

        Assert.True(table.Count == table.Distinct().Count(), $"The keyword table lists a word twice: {string.Join(", ", table.GroupBy(w => w).Where(g => g.Count() > 1).Select(g => g.Key))}");
        var missing = lexer.Except(table).Order().ToList();
        var extra = table.Except(lexer).Order().ToList();
        Assert.True(missing.Count == 0, $"The lexer reserves words the reference's keyword table does not list: {string.Join(", ", missing)}");
        Assert.True(extra.Count == 0, $"The reference's keyword table lists words the lexer does not reserve: {string.Join(", ", extra)}");
    }

    [Fact]
    public void Each_keywords_status_matches_whether_the_compiler_uses_it()
    {
        var used = KeywordsTheCompilerUses();
        var wrong = KeywordTable()
            .Where(row => row.Used != used.Contains(row.Word))
            .Select(row => $"'{row.Word}' is marked {(row.Used ? "Used" : "Reserved")}, but the compiler {(used.Contains(row.Word) ? "uses" : "does not use")} it")
            .ToList();
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public void Every_used_keyword_appears_in_a_complete_example()
    {
        var keywords = LexerKeywords();
        var seen = Examples()
            .Where(example => example.Kind == ExampleKind.Complete)
            .SelectMany(example => new Lexer(example.Source, new DiagnosticBag()).Tokenize())
            .Select(token => token.Kind)
            .ToHashSet();
        var unshown = KeywordTable()
            .Where(row => row.Used && !seen.Contains(keywords[row.Word]))
            .Select(row => row.Word)
            .ToList();
        Assert.True(unshown.Count == 0, $"No complete example in the reference uses these keywords: {string.Join(", ", unshown)}");
    }

    [Theory]
    [MemberData(nameof(CompleteExamples))]
    public void Every_complete_example_compiles_without_errors(string module, string source)
    {
        var diagnostics = new DiagnosticBag();
        var parsed = Parser.Parse(source, diagnostics);
        new Checker(parsed, diagnostics).Check();
        var errors = diagnostics.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => $"line {d.Span.Line}: {d.Code} {d.Message}")
            .ToList();
        Assert.True(errors.Count == 0, $"The example '{module}' in the reference does not compile:\n{string.Join("\n", errors)}");
    }

    public static TheoryData<string, string> CompleteExamples()
    {
        var data = new TheoryData<string, string>();
        foreach (var example in Examples().Where(e => e.Kind == ExampleKind.Complete))
            data.Add(example.Module, example.Source);
        return data;
    }

    [Fact]
    public void Every_example_is_complete_or_marked_as_a_fragment()
    {
        var examples = Examples();
        Assert.True(examples.Count(e => e.Kind == ExampleKind.Complete) >= 5, "The reference should keep its complete examples.");
        var unmarked = examples.Where(e => e.Kind == ExampleKind.Unmarked).Select(e => e.Module).ToList();
        Assert.True(unmarked.Count == 0,
            $"These aol blocks neither start with 'module' nor are marked 'aol fragment': {string.Join(", ", unmarked)}");
    }

    [Fact]
    public void The_appendix_names_every_lexing_and_parsing_method()
    {
        var syntax = Path.Combine(Root, "src", "AgentOS.Language", "Syntax");
        var methods = Methods(File.ReadAllText(Path.Combine(syntax, "Lexer.cs")), "Lex")
            .Concat(Methods(File.ReadAllText(Path.Combine(syntax, "Parser.cs")), "Parse"))
            .ToHashSet();
        var listed = Appendix().Keys.ToHashSet();

        var missing = methods.Except(listed).Order().ToList();
        var stale = listed.Except(methods).Order().ToList();
        Assert.True(missing.Count == 0, $"The compiler has methods the reference's appendix does not list: {string.Join(", ", missing)}");
        Assert.True(stale.Count == 0, $"The reference's appendix lists methods the compiler does not have: {string.Join(", ", stale)}");
    }

    [Fact]
    public void Every_grammar_rule_is_defined_once_and_mapped_to_a_method()
    {
        var defined = GrammarRules();
        var duplicates = defined.GroupBy(r => r).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.True(duplicates.Count == 0, $"The grammar defines these rules twice: {string.Join(", ", duplicates)}");

        var mapped = Appendix().Values.SelectMany(rules => rules).ToHashSet();
        var unmapped = defined.Except(mapped).Order().ToList();
        var undefined = mapped.Except(defined).Order().ToList();
        Assert.True(unmapped.Count == 0, $"The appendix maps no method to these grammar rules: {string.Join(", ", unmapped)}");
        Assert.True(undefined.Count == 0, $"The appendix names rules the grammar does not define: {string.Join(", ", undefined)}");

        var keywordRules = KeywordTable().Where(row => row.Used).Select(row => (row.Word, row.Rule)).Where(r => !defined.Contains(r.Rule)).ToList();
        Assert.True(keywordRules.Count == 0, $"The keyword table names rules the grammar does not define: {string.Join(", ", keywordRules.Select(r => $"{r.Word} -> {r.Rule}"))}");
    }

    // ----- reading the compiler -----

    /// <summary>Every reserved word, by its text. The lexer exposes the kinds; the text is the kind's name without
    /// "Keyword", lowercased, and lexing that text must give back the kind.</summary>
    private static Dictionary<string, SyntaxKind> LexerKeywords()
    {
        var keywords = new Dictionary<string, SyntaxKind>();
        foreach (var kind in Lexer.KeywordKinds)
        {
            var name = kind.ToString();
            Assert.EndsWith("Keyword", name);
            var text = name[..^"Keyword".Length].ToLowerInvariant();
            var token = new Lexer(text, new DiagnosticBag()).Tokenize()[0];
            Assert.True(token.Kind == kind, $"The lexer reserves {kind}, whose text is not '{text}'. Teach LexerKeywords in this test its text.");
            keywords.Add(text, kind);
        }
        return keywords;
    }

    /// <summary>The keywords the compiler gives a meaning: those whose kind is named outside the lexer's keyword table.</summary>
    private static HashSet<string> KeywordsTheCompilerUses()
    {
        var language = Path.Combine(Root, "src", "AgentOS.Language");
        var source = string.Join("\n", Directory.EnumerateFiles(language, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(file => Path.GetFileName(file) is not ("Lexer.cs" or "SyntaxKind.cs"))
            .Select(File.ReadAllText));
        return LexerKeywords()
            .Where(pair => Regex.IsMatch(source, $@"\bSyntaxKind\.{pair.Value}\b"))
            .Select(pair => pair.Key)
            .ToHashSet();
    }

    private static IEnumerable<string> Methods(string source, string prefix) =>
        Regex.Matches(source, $@"^\s*(?:public|private|internal)\s+(?:static\s+)?\S+\s+({prefix}\w*)\(", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value);

    // ----- reading the reference -----

    private sealed record KeywordRow(string Word, bool Used, string Rule);

    private static List<KeywordRow> KeywordTable() =>
        Regex.Matches(Reference, @"^\| `(?<word>[a-z]+)` \| (?<status>Used|Reserved) \| [^\n]*? \| (?:`(?<rule>\w+)`|—) \| [^\n]*\|$", RegexOptions.Multiline)
            .Select(m => new KeywordRow(m.Groups["word"].Value, m.Groups["status"].Value == "Used", m.Groups["rule"].Value))
            .ToList();

    private enum ExampleKind { Complete, Fragment, Unmarked }

    private sealed record Example(ExampleKind Kind, string Module, string Source);

    private static List<Example> Examples() =>
        Regex.Matches(Reference, @"^```aol(?<info>[^\n]*)\n(?<code>.*?)^```$", RegexOptions.Multiline | RegexOptions.Singleline)
            .Select(m =>
            {
                var info = m.Groups["info"].Value.Trim();
                var code = m.Groups["code"].Value;
                var first = code.Split('\n').FirstOrDefault(line => line.Trim().Length > 0)?.Trim() ?? "";
                var kind = info == "fragment" ? ExampleKind.Fragment
                    : info.Length == 0 && first.StartsWith("module ", StringComparison.Ordinal) ? ExampleKind.Complete
                    : ExampleKind.Unmarked;
                return new Example(kind, first, code);
            })
            .ToList();

    private static List<string> GrammarRules() =>
        Regex.Matches(Reference, @"^```ebnf\n(?<code>.*?)^```$", RegexOptions.Multiline | RegexOptions.Singleline)
            .SelectMany(block => Regex.Matches(block.Groups["code"].Value, @"^([A-Za-z][A-Za-z0-9]*)\s*=", RegexOptions.Multiline))
            .Select(m => m.Groups[1].Value)
            .ToList();

    private static Dictionary<string, List<string>> Appendix()
    {
        var start = Reference.IndexOf("## Appendix: where each rule is in the compiler", StringComparison.Ordinal);
        Assert.True(start >= 0, "The reference has no appendix mapping methods to rules.");
        return Regex.Matches(Reference[start..], @"^\| `(?<method>(?:Lex|Parse)\w*)` \| (?<rules>[^\n]*) \|$", RegexOptions.Multiline)
            .ToDictionary(
                m => m.Groups["method"].Value,
                m => Regex.Matches(m.Groups["rules"].Value, @"`(\w+)`").Select(r => r.Groups[1].Value).ToList());
    }

    private static string FindRepositoryRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "AgentOS.slnx")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }
}
