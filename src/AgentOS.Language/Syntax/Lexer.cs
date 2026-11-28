using System.Globalization;
using System.Text;
using AgentOS.Language.Diagnostics;

namespace AgentOS.Language.Syntax;

/// <summary>
/// Tokenizes AOL source (AOL §3.3, Appendix A/B). Scope of this first pass: the keyword table,
/// identifiers, int/decimal numbers, single/double-quoted strings with standard escapes,
/// triple-quoted dedented strings, line/doc/block comments, and the punctuation CEL-shaped
/// expressions and declarations need. Quantity literals (<c>2 USD</c>, <c>128k tokens</c>, <c>80%</c>)
/// are only partly a lexer concern here: a numeric literal's immediate <c>k</c>/<c>m</c>/<c>b</c>
/// magnitude suffix (no space) is folded into the number itself; the following unit word or a
/// directly-adjacent <c>%</c> is left as separate tokens for <see cref="Parser"/> to fold into a
/// <see cref="Ast.QuantityLiteral"/>, since deciding that needs expression-position context a
/// lexer doesn't have.
/// </summary>
public sealed class Lexer
{
    private static readonly Dictionary<string, SyntaxKind> Keywords = new()
    {
        ["package"] = SyntaxKind.PackageKeyword, ["version"] = SyntaxKind.VersionKeyword,
        ["edition"] = SyntaxKind.EditionKeyword, ["depends"] = SyntaxKind.DependsKeyword,
        ["extensions"] = SyntaxKind.ExtensionsKeyword,
        ["module"] = SyntaxKind.ModuleKeyword, ["import"] = SyntaxKind.ImportKeyword,
        ["as"] = SyntaxKind.AsKeyword, ["public"] = SyntaxKind.PublicKeyword,
        ["type"] = SyntaxKind.TypeKeyword, ["enum"] = SyntaxKind.EnumKeyword,
        ["union"] = SyntaxKind.UnionKeyword, ["artifact"] = SyntaxKind.ArtifactKeyword,
        ["capability"] = SyntaxKind.CapabilityKeyword, ["effects"] = SyntaxKind.EffectsKeyword,
        ["quality"] = SyntaxKind.QualityKeyword, ["cost"] = SyntaxKind.CostKeyword,
        ["estimate"] = SyntaxKind.EstimateKeyword, ["per"] = SyntaxKind.PerKeyword,
        ["agent"] = SyntaxKind.AgentKeyword, ["role"] = SyntaxKind.RoleKeyword,
        ["from"] = SyntaxKind.FromKeyword, ["provides"] = SyntaxKind.ProvidesKeyword,
        ["uses"] = SyntaxKind.UsesKeyword, ["model"] = SyntaxKind.ModelKeyword,
        ["require"] = SyntaxKind.RequireKeyword, ["prefer"] = SyntaxKind.PreferKeyword,
        ["pin"] = SyntaxKind.PinKeyword, ["autonomy"] = SyntaxKind.AutonomyKeyword,
        ["allow"] = SyntaxKind.AllowKeyword, ["deny"] = SyntaxKind.DenyKeyword,
        ["context"] = SyntaxKind.ContextKeyword, ["profile"] = SyntaxKind.ProfileKeyword,
        ["execution"] = SyntaxKind.ExecutionKeyword, ["concurrency"] = SyntaxKind.ConcurrencyKeyword,
        ["behavior"] = SyntaxKind.BehaviorKeyword,
        ["trait"] = SyntaxKind.TraitKeyword, ["extends"] = SyntaxKind.ExtendsKeyword,
        ["with"] = SyntaxKind.WithKeyword,
        ["objective"] = SyntaxKind.ObjectiveKeyword, ["work"] = SyntaxKind.WorkKeyword,
        ["by"] = SyntaxKind.ByKeyword, ["after"] = SyntaxKind.AfterKeyword,
        ["accept"] = SyntaxKind.AcceptKeyword, ["soft"] = SyntaxKind.SoftKeyword,
        ["competing"] = SyntaxKind.CompetingKeyword, ["select"] = SyntaxKind.SelectKeyword,
        ["best"] = SyntaxKind.BestKeyword, ["outcome"] = SyntaxKind.OutcomeKeyword,
        ["plan"] = SyntaxKind.PlanKeyword, ["trigger"] = SyntaxKind.TriggerKeyword,
        // "deadline" is a contextual keyword (AOL §Appendix B): reserved only inside the clause
        // that uses it, an ordinary identifier everywhere else (e.g. `input deadline: Duration`).
        // Not in the lexer's keyword table for that reason; the parser recognizes it by text
        // where it needs to (not yet implemented — no deadline clause is parsed today).
        ["limit"] = SyntaxKind.LimitKeyword,
        ["holds"] = SyntaxKind.HoldsKeyword, ["check"] = SyntaxKind.CheckKeyword,
        ["repair"] = SyntaxKind.RepairKeyword, ["every"] = SyntaxKind.EveryKeyword,
        ["space"] = SyntaxKind.SpaceKeyword, ["members"] = SyntaxKind.MembersKeyword,
        ["protocol"] = SyntaxKind.ProtocolKeyword, ["share"] = SyntaxKind.ShareKeyword,
        ["retain"] = SyntaxKind.RetainKeyword, ["promote"] = SyntaxKind.PromoteKeyword,
        ["when"] = SyntaxKind.WhenKeyword,
        ["contract"] = SyntaxKind.ContractKeyword, ["for"] = SyntaxKind.ForKeyword,
        ["advise"] = SyntaxKind.AdviseKeyword, ["independent"] = SyntaxKind.IndependentKeyword,
        ["calibrated"] = SyntaxKind.CalibratedKeyword, ["fallback"] = SyntaxKind.FallbackKeyword,
        ["inconclusive"] = SyntaxKind.InconclusiveKeyword,
        ["audit"] = SyntaxKind.AuditKeyword, ["remediate"] = SyntaxKind.RemediateKeyword,
        ["revise"] = SyntaxKind.ReviseKeyword, ["max"] = SyntaxKind.MaxKeyword,
        ["escalate"] = SyntaxKind.EscalateKeyword, ["request"] = SyntaxKind.RequestKeyword,
        ["waiver"] = SyntaxKind.WaiverKeyword, ["fail"] = SyntaxKind.FailKeyword,
        // "confidence" is not in AOL's reserved-keyword list at all (AOL §Appendix B) — it is an
        // ordinary identifier (e.g. the Claim.confidence field), recognized by text only in the
        // one clause that uses it as a word ("inconclusive below confidence 0.7"), which this
        // parser does not implement yet.
        ["evaluator"] = SyntaxKind.EvaluatorKeyword, ["implemented"] = SyntaxKind.ImplementedKeyword,
        ["judged"] = SyntaxKind.JudgedKeyword, ["rubric"] = SyntaxKind.RubricKeyword,
        ["policy"] = SyntaxKind.PolicyKeyword, ["requires"] = SyntaxKind.RequiresKeyword,
        ["application"] = SyntaxKind.ApplicationKeyword, ["input"] = SyntaxKind.InputKeyword,
        ["output"] = SyntaxKind.OutputKeyword, ["config"] = SyntaxKind.ConfigKeyword,
        ["budget"] = SyntaxKind.BudgetKeyword, ["warn"] = SyntaxKind.WarnKeyword,
        ["at"] = SyntaxKind.AtKeyword, ["approval"] = SyntaxKind.ApprovalKeyword,
        ["on"] = SyntaxKind.OnKeyword, ["where"] = SyntaxKind.WhereKeyword,
        ["activate"] = SyntaxKind.ActivateKeyword, ["assign"] = SyntaxKind.AssignKeyword,
        ["switch"] = SyntaxKind.SwitchKeyword, ["to"] = SyntaxKind.ToKeyword,
        ["notify"] = SyntaxKind.NotifyKeyword, ["suspend"] = SyntaxKind.SuspendKeyword,
        ["resume"] = SyntaxKind.ResumeKeyword, ["cancel"] = SyntaxKind.CancelKeyword,
        ["propose"] = SyntaxKind.ProposeKeyword, ["emit"] = SyntaxKind.EmitKeyword,
        ["reoptimize"] = SyntaxKind.ReoptimizeKeyword,
        ["let"] = SyntaxKind.LetKeyword, ["match"] = SyntaxKind.MatchKeyword,
        ["test"] = SyntaxKind.TestKeyword, ["given"] = SyntaxKind.GivenKeyword,
        ["expect"] = SyntaxKind.ExpectKeyword, ["optimize"] = SyntaxKind.OptimizeKeyword,
        ["true"] = SyntaxKind.TrueKeyword, ["false"] = SyntaxKind.FalseKeyword,
        ["null"] = SyntaxKind.NullKeyword,
        ["in"] = SyntaxKind.InKeyword, ["not"] = SyntaxKind.NotKeyword,
        ["and"] = SyntaxKind.AndKeyword, ["or"] = SyntaxKind.OrKeyword,
    };

    /// <summary>Every <see cref="SyntaxKind"/> the lexer can produce for a reserved word — used by
    /// <see cref="Parser"/> to accept a keyword as a member name after '.', since AOL's own
    /// reserved words (<c>output</c>, <c>role</c>, ...) are legitimate field names elsewhere in
    /// the language (AOL §Appendix B's contextual-keyword note).</summary>
    public static readonly HashSet<SyntaxKind> KeywordKinds = new(Keywords.Values);

    private readonly string _text;
    private readonly DiagnosticBag _diagnostics;
    private int _pos;
    private int _line = 1;
    private int _lineStart;

    public Lexer(string text, DiagnosticBag diagnostics)
    {
        _text = text;
        _diagnostics = diagnostics;
    }

    /// <summary>Tokenizes the whole input, including a trailing <see cref="SyntaxKind.EndOfFile"/> token.</summary>
    public List<Token> Tokenize()
    {
        var tokens = new List<Token>();
        Token t;
        do
        {
            t = NextToken();
            tokens.Add(t);
        } while (t.Kind != SyntaxKind.EndOfFile);
        return tokens;
    }

    private char Current => _pos < _text.Length ? _text[_pos] : '\0';
    private char Peek(int offset = 1) => _pos + offset < _text.Length ? _text[_pos + offset] : '\0';

    private TextSpan SpanFrom(int start) => new(start, _pos - start, _line, start - _lineStart + 1);

    private void Advance()
    {
        if (Current == '\n') { _line++; _lineStart = _pos + 1; }
        _pos++;
    }

    private Token NextToken()
    {
        SkipInsignificantWhitespace();

        int start = _pos;
        if (_pos >= _text.Length)
            return new Token(SyntaxKind.EndOfFile, "", SpanFrom(start));

        char c = Current;

        if (c == '/' && Peek() == '/')
            return LexLineComment(start);
        if (c == '/' && Peek() == '*')
            return LexBlockComment(start);
        if (c == '"' && Peek() == '"' && Peek(2) == '"')
            return LexTripleQuotedString(start);
        if (c is '\'' or '"')
            return LexStringLiteral(start, c);
        if (char.IsDigit(c))
            return LexNumber(start);
        if (char.IsLetter(c) || c == '_')
            return LexIdentifierOrKeyword(start);

        return LexPunctuation(start);
    }

    private void SkipInsignificantWhitespace()
    {
        while (_pos < _text.Length && (Current == ' ' || Current == '\t' || Current == '\r' || Current == '\n'))
            Advance();
    }

    private Token LexLineComment(int start)
    {
        bool isDoc = Peek(2) == '/';
        while (_pos < _text.Length && Current != '\n') Advance();
        var text = _text[start.._pos];
        return new Token(isDoc ? SyntaxKind.DocComment : SyntaxKind.LineComment, text, SpanFrom(start));
    }

    private Token LexBlockComment(int start)
    {
        Advance(); Advance(); // '/*'
        while (_pos < _text.Length && !(Current == '*' && Peek() == '/')) Advance();
        if (_pos < _text.Length) { Advance(); Advance(); }
        else _diagnostics.ReportError("AOL1001", "Unterminated block comment", SpanFrom(start));
        return new Token(SyntaxKind.BlockComment, _text[start.._pos], SpanFrom(start));
    }

    private Token LexTripleQuotedString(int start)
    {
        Advance(); Advance(); Advance(); // opening """
        int contentStart = _pos;
        while (_pos < _text.Length && !(Current == '"' && Peek() == '"' && Peek(2) == '"'))
            Advance();
        string raw = _text[contentStart.._pos];
        if (_pos < _text.Length) { Advance(); Advance(); Advance(); }
        else _diagnostics.ReportError("AOL1002", "Unterminated triple-quoted string", SpanFrom(start));

        return new Token(SyntaxKind.TripleQuotedString, _text[start.._pos], SpanFrom(start), Dedent(raw));
    }

    /// <summary>Strips the common leading indentation from a triple-quoted block, and its leading/trailing blank line (AOL §3.3).</summary>
    internal static string Dedent(string raw)
    {
        var lines = raw.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[0].Trim().Length == 0) lines.RemoveAt(0);
        if (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);

        int commonIndent = lines.Where(l => l.Trim().Length > 0)
            .Select(l => l.TakeWhile(ch => ch == ' ').Count())
            .DefaultIfEmpty(0)
            .Min();

        return string.Join('\n', lines.Select(l => l.Length >= commonIndent ? l[commonIndent..] : l.TrimStart()));
    }

    private Token LexStringLiteral(int start, char quote)
    {
        Advance(); // opening quote
        var sb = new StringBuilder();
        while (_pos < _text.Length && Current != quote)
        {
            if (Current == '\\' && _pos + 1 < _text.Length)
            {
                Advance();
                sb.Append(Current switch
                {
                    'n' => '\n', 't' => '\t', 'r' => '\r', '\\' => '\\',
                    '\'' => '\'', '"' => '"', _ => Current,
                });
                Advance();
            }
            else if (Current == '\n')
            {
                _diagnostics.ReportError("AOL1003", "Unterminated string literal", SpanFrom(start));
                break;
            }
            else
            {
                sb.Append(Current);
                Advance();
            }
        }
        if (Current == quote) Advance();
        else if (_pos >= _text.Length)
            _diagnostics.ReportError("AOL1003", "Unterminated string literal", SpanFrom(start));

        return new Token(SyntaxKind.StringLiteral, _text[start.._pos], SpanFrom(start), sb.ToString());
    }

    private static readonly Dictionary<char, int> MagnitudeSuffixes = new() { ['k'] = 1_000, ['K'] = 1_000, ['m'] = 1_000_000, ['M'] = 1_000_000, ['b'] = 1_000_000_000, ['B'] = 1_000_000_000 };

    private Token LexNumber(int start)
    {
        while (char.IsDigit(Current)) Advance();
        bool isDecimal = false;
        if (Current == '.' && char.IsDigit(Peek()))
        {
            isDecimal = true;
            Advance();
            while (char.IsDigit(Current)) Advance();
        }

        string numText = _text[start.._pos];

        // Immediately-adjacent magnitude suffix (no space): "128k" folds into the literal itself.
        if (!isDecimal && MagnitudeSuffixes.TryGetValue(Current, out var multiplier) && !char.IsLetterOrDigit(Peek()))
        {
            Advance();
            var scaled = long.Parse(numText, CultureInfo.InvariantCulture) * multiplier;
            return new Token(SyntaxKind.IntLiteral, _text[start.._pos], SpanFrom(start), scaled);
        }

        if (isDecimal)
            return new Token(SyntaxKind.DecimalLiteral, numText, SpanFrom(start), decimal.Parse(numText, CultureInfo.InvariantCulture));

        return new Token(SyntaxKind.IntLiteral, numText, SpanFrom(start), long.Parse(numText, CultureInfo.InvariantCulture));
    }

    private Token LexIdentifierOrKeyword(int start)
    {
        while (char.IsLetterOrDigit(Current) || Current == '_') Advance();
        string text = _text[start.._pos];
        var kind = Keywords.GetValueOrDefault(text, SyntaxKind.Identifier);
        return new Token(kind, text, SpanFrom(start));
    }

    private Token LexPunctuation(int start)
    {
        char c = Current;
        Advance();
        SyntaxKind kind = c switch
        {
            '{' => SyntaxKind.OpenBrace, '}' => SyntaxKind.CloseBrace,
            '(' => SyntaxKind.OpenParen, ')' => SyntaxKind.CloseParen,
            '[' => SyntaxKind.OpenBracket, ']' => SyntaxKind.CloseBracket,
            ',' => SyntaxKind.Comma, ':' => SyntaxKind.Colon, ';' => SyntaxKind.Semicolon,
            '@' => SyntaxKind.At,
            '.' when Current == '.' => Two(SyntaxKind.DotDot),
            '.' => SyntaxKind.Dot,
            '?' when Current == '.' => Two(SyntaxKind.QuestionDot),
            '?' when Current == '?' => Two(SyntaxKind.QuestionQuestion),
            '?' => SyntaxKind.Question,
            '=' when Current == '=' => Two(SyntaxKind.EqualsEquals),
            '=' => SyntaxKind.Equals,
            '!' when Current == '=' => Two(SyntaxKind.BangEquals),
            '!' => SyntaxKind.Bang,
            '+' => SyntaxKind.Plus,
            '-' when Current == '>' => Two(SyntaxKind.Arrow),
            '-' => SyntaxKind.Minus,
            '*' => SyntaxKind.Star,
            '/' => SyntaxKind.Slash, '%' => SyntaxKind.Percent,
            '<' when Current == '=' => Two(SyntaxKind.LessEquals),
            '<' => SyntaxKind.Less,
            '>' when Current == '=' => Two(SyntaxKind.GreaterEquals),
            '>' => SyntaxKind.Greater,
            '&' when Current == '&' => Two(SyntaxKind.AmpAmp),
            '|' when Current == '|' => Two(SyntaxKind.PipePipe),
            _ => SyntaxKind.BadToken,
        };

        if (kind == SyntaxKind.BadToken)
            _diagnostics.ReportError("AOL1000", $"Unexpected character '{c}'", SpanFrom(start));

        return new Token(kind, _text[start.._pos], SpanFrom(start));

        SyntaxKind Two(SyntaxKind k) { Advance(); return k; }
    }
}
