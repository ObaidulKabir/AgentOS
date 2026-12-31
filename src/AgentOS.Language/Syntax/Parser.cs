using AgentOS.Language.Ast;
using AgentOS.Language.Diagnostics;

namespace AgentOS.Language.Syntax;

/// <summary>
/// Recursive-descent parser for the AOL language MVP subset (AOL §13).
///
/// Covered: module header and imports; <c>type</c> (record and alias/refinement forms),
/// <c>artifact</c>, <c>enum</c>; <c>capability</c> (parameters, return type, <c>effects</c>);
/// <c>contract</c> (criteria, independence, <c>remediate</c>); <c>agent</c> (<c>role</c>, <c>provides</c>, <c>uses</c>, <c>model</c>, <c>autonomy</c>,
/// <c>extends</c>/<c>with</c>); <c>application</c> (<c>input</c>, <c>output</c>, <c>config</c>,
/// <c>budget</c>, <c>space</c>, <c>objective</c> with declared <c>work</c> items); and the full
/// CEL-shaped expression grammar (AOL §6) these embed — literals, quantities, lists, member and
/// index access, calls, unary/binary operators with CEL-like precedence, ranges with <c>in</c>,
/// ternary, null-coalescing.
///
/// Not yet covered (left for later passes): <c>trait</c>, agent <c>profile</c>/<c>context</c>
/// sections, <c>union</c> types, <c>evaluator</c>/<c>policy</c>/<c>on</c>/<c>test</c>
/// declarations, pattern matching (<c>match</c>), competitive work (<c>competing</c>), and
/// remediation blocks. An unrecognized member inside a body is a diagnostic, not a silent skip.
/// </summary>
public sealed class Parser
{
    private readonly List<Token> _tokens;
    private readonly DiagnosticBag _diagnostics;
    private int _pos;

    private static readonly HashSet<string> UnitWords =
        ["USD", "EUR", "GBP", "tokens", "min", "minute", "minutes", "sec", "second", "seconds", "hour", "hours", "day", "days", "ms", "B", "KB", "MB", "GB", "KiB", "MiB", "GiB", "cores"];

    public Parser(List<Token> tokens, DiagnosticBag diagnostics)
    {
        _tokens = tokens;
        _diagnostics = diagnostics;
    }

    public static ModuleFile Parse(string source, DiagnosticBag diagnostics)
    {
        var tokens = new Lexer(source, diagnostics).Tokenize();
        return new Parser(tokens, diagnostics).ParseModuleFile();
    }

    /// <summary>Parses a standalone AOL expression (for example a reaction's <c>where</c> guard) and reports trailing tokens.</summary>
    public static Expr ParseStandaloneExpression(string source, DiagnosticBag diagnostics)
    {
        var tokens = new Lexer(source, diagnostics).Tokenize();
        var parser = new Parser(tokens, diagnostics);
        var expr = parser.ParseExpression();
        if (!parser.Is(SyntaxKind.EndOfFile))
        {
            diagnostics.ReportError("AOL2099", $"Unexpected token '{parser.Current.Text}' after expression", parser.Current.Span);
        }

        return expr;
    }

    // ----- token stream helpers -----

    private Token Current => _tokens[_pos];
    private Token PeekAt(int offset) => _tokens[Math.Min(_pos + offset, _tokens.Count - 1)];
    private bool Is(SyntaxKind kind) => Current.Kind == kind;

    private Token Advance()
    {
        var t = Current;
        if (_pos < _tokens.Count - 1) _pos++;
        SkipComments();
        return t;
    }

    private void SkipComments()
    {
        while (Is(SyntaxKind.LineComment) || Is(SyntaxKind.DocComment) || Is(SyntaxKind.BlockComment))
            if (_pos < _tokens.Count - 1) _pos++; else break;
    }

    private Token Expect(SyntaxKind kind, string context)
    {
        if (Current.Kind == kind) return Advance();
        _diagnostics.ReportError("AOL2001", $"Expected {kind} {context}, found {Current.Kind} '{Current.Text}'", Current.Span);
        return Current; // don't advance past EOF on error; caller loops rely on EOF to terminate
    }

    private string? ConsumeDocCommentBefore()
    {
        // Doc comments were skipped by SkipComments(); recovering their text would need the raw
        // token list without skipping — deferred along with CSM trivia (ADR-0011) for now.
        return null;
    }

    // ----- module -----

    private ModuleFile ParseModuleFile()
    {
        SkipComments();
        int start = Current.Span.Start;
        string moduleName = "";
        if (Is(SyntaxKind.ModuleKeyword))
        {
            Advance();
            moduleName = ParseQualifiedName();
        }
        else
        {
            _diagnostics.ReportError("AOL2002", "Expected 'module' declaration at the start of the file", Current.Span);
        }

        var imports = new List<ImportDecl>();
        while (Is(SyntaxKind.ImportKeyword))
            imports.Add(ParseImport());

        var decls = new List<Declaration>();
        while (!Is(SyntaxKind.EndOfFile))
        {
            var before = _pos;
            decls.Add(ParseDeclaration());
            if (_pos == before) Advance(); // guarantee forward progress on unrecoverable errors
        }

        return new ModuleFile(moduleName, imports, decls, SpanTo(start));
    }

    private string ParseQualifiedName()
    {
        var sb = new System.Text.StringBuilder(Expect(SyntaxKind.Identifier, "in qualified name").Text);
        while (Is(SyntaxKind.Dot) && PeekAt(1).Kind == SyntaxKind.Identifier)
        {
            Advance();
            sb.Append('.').Append(Advance().Text);
        }
        return sb.ToString();
    }

    private ImportDecl ParseImport()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.ImportKeyword, "");
        string name = ParseQualifiedName();
        string? alias = null;
        if (Is(SyntaxKind.AsKeyword)) { Advance(); alias = Expect(SyntaxKind.Identifier, "as import alias").Text; }
        return new ImportDecl(name, alias, SpanTo(start));
    }

    private Declaration ParseDeclaration()
    {
        bool isPublic = false;
        if (Is(SyntaxKind.PublicKeyword)) { Advance(); isPublic = true; }

        return Current.Kind switch
        {
            SyntaxKind.TypeKeyword => ParseTypeDecl(isPublic),
            SyntaxKind.ArtifactKeyword => ParseArtifactDecl(isPublic),
            SyntaxKind.EnumKeyword => ParseEnumDecl(isPublic),
            SyntaxKind.UnionKeyword => ParseUnionDecl(isPublic),
            SyntaxKind.CapabilityKeyword => ParseCapabilityDecl(isPublic),
            SyntaxKind.AgentKeyword => ParseAgentDecl(isPublic),
            SyntaxKind.TraitKeyword => ParseTraitDecl(),
            SyntaxKind.ContractKeyword => ParseContractDecl(isPublic),
            SyntaxKind.EvaluatorKeyword => ParseEvaluatorDecl(isPublic),
            SyntaxKind.ApplicationKeyword => ParseApplicationDecl(isPublic),
            SyntaxKind.TestKeyword => ParseTestDecl(),
            SyntaxKind.Identifier when Current.Text == "workspace" => ParseWorkspaceDecl(isPublic),
            SyntaxKind.Identifier when Current.Text == "command" => ParseCommandDecl(isPublic),
            _ => UnrecognizedDeclaration(),
        };
    }

    private Declaration UnrecognizedDeclaration()
    {
        _diagnostics.ReportError("AOL2003",
            $"'{Current.Text}' does not start a declaration this parser supports yet (trait/union/contract/evaluator/policy/on/test are not implemented)",
            Current.Span);
        var span = Current.Span;
        Advance();
        return new UnsupportedDecl(span);
    }

    // ----- type / artifact / enum -----

    private TypeDecl ParseTypeDecl(bool isPublic)
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.TypeKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as type name").Text;

        if (Is(SyntaxKind.Equals))
        {
            Advance();
            var aliasOf = ParseTypeRef();
            return new TypeDecl(isPublic, name, aliasOf, [], ConsumeDocCommentBefore(), SpanTo(start));
        }

        Expect(SyntaxKind.OpenBrace, "to start a record type body");
        var fields = ParseFieldList();
        Expect(SyntaxKind.CloseBrace, "to close the record type body");
        return new TypeDecl(isPublic, name, null, fields, ConsumeDocCommentBefore(), SpanTo(start));
    }

    private ArtifactDecl ParseArtifactDecl(bool isPublic)
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.ArtifactKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as artifact name").Text;
        Expect(SyntaxKind.OpenBrace, "to start the artifact body");
        var fields = ParseFieldList();
        Expect(SyntaxKind.CloseBrace, "to close the artifact body");
        return new ArtifactDecl(isPublic, name, fields, ConsumeDocCommentBefore(), SpanTo(start));
    }

    private List<FieldDecl> ParseFieldList()
    {
        var fields = new List<FieldDecl>();
        while (Is(SyntaxKind.Identifier) && PeekAt(1).Kind == SyntaxKind.Colon)
        {
            int fStart = Current.Span.Start;
            string fname = Advance().Text;
            Expect(SyntaxKind.Colon, "after field name");
            var type = ParseTypeRef();
            Expr? def = null;
            if (Is(SyntaxKind.Equals)) { Advance(); def = ParseExpression(); }
            fields.Add(new FieldDecl(fname, type, def, SpanTo(fStart)));
        }
        return fields;
    }

    private EnumDecl ParseEnumDecl(bool isPublic)
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.EnumKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as enum name").Text;
        Expect(SyntaxKind.OpenBrace, "to start the enum body");
        var members = new List<string>();
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (!Is(SyntaxKind.Identifier))
            {
                Expect(SyntaxKind.Identifier, "as enum member"); // reports AOL2001
                Advance(); // skip the bad token, so the loop always moves on
                continue;
            }
            members.Add(Advance().Text);
            if (Is(SyntaxKind.Comma)) Advance();
        }
        Expect(SyntaxKind.CloseBrace, "to close the enum body");
        return new EnumDecl(isPublic, name, members, ConsumeDocCommentBefore(), SpanTo(start));
    }

    private UnionDecl ParseUnionDecl(bool isPublic)
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.UnionKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as union name").Text;
        Expect(SyntaxKind.OpenBrace, "to start the union body");
        var cases = new List<UnionCase>();
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (!Is(SyntaxKind.Identifier))
            {
                _diagnostics.ReportError("AOL2001",
                    $"Expected a union case name, found '{Current.Text}'", Current.Span);
                Advance();
                continue;
            }

            string caseName = Expect(SyntaxKind.Identifier, "as a union case name").Text;
            var fields = new List<FieldDecl>();
            if (Is(SyntaxKind.OpenParen))
            {
                Advance();
                if (!Is(SyntaxKind.CloseParen))
                {
                    fields.Add(ParseUnionCaseField());
                    while (Is(SyntaxKind.Comma)) { Advance(); fields.Add(ParseUnionCaseField()); }
                }
                Expect(SyntaxKind.CloseParen, "to close the union case's fields");
            }
            cases.Add(new UnionCase(caseName, fields));
            if (Is(SyntaxKind.Comma)) Advance();
        }
        Expect(SyntaxKind.CloseBrace, "to close the union body");
        return new UnionDecl(isPublic, name, cases, ConsumeDocCommentBefore(), SpanTo(start));
    }

    private FieldDecl ParseUnionCaseField()
    {
        int start = Current.Span.Start;
        string name = Expect(SyntaxKind.Identifier, "as a union case field name").Text;
        Expect(SyntaxKind.Colon, "after a union case field name");
        var type = ParseTypeRef();
        return new FieldDecl(name, type, null, SpanTo(start));
    }

    // ----- type references -----

    private TypeRef ParseTypeRef()
    {
        int start = Current.Span.Start;
        string name = Expect(SyntaxKind.Identifier, "as a type name").Text;

        var typeArgs = new List<TypeRef>();
        if (Is(SyntaxKind.Less))
        {
            Advance();
            typeArgs.Add(ParseTypeRef());
            while (Is(SyntaxKind.Comma)) { Advance(); typeArgs.Add(ParseTypeRef()); }
            Expect(SyntaxKind.Greater, "to close generic type arguments");
        }

        bool isOptional = false;
        if (Is(SyntaxKind.Question)) { Advance(); isOptional = true; }

        Expr? refinement = null;
        if (Is(SyntaxKind.WhereKeyword)) { Advance(); refinement = ParseExpression(); }

        return new TypeRef(name, typeArgs, isOptional, refinement, SpanTo(start));
    }

    // ----- capability -----

    private CapabilityDecl ParseCapabilityDecl(bool isPublic)
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.CapabilityKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as capability name").Text;
        Expect(SyntaxKind.OpenParen, "to start the parameter list");
        var parameters = ParseParameterList();
        Expect(SyntaxKind.CloseParen, "to close the parameter list");
        Expect(SyntaxKind.Arrow, "before the capability's return type");
        var returnType = ParseTypeRef();

        var effects = EffectClass.None;
        if (Is(SyntaxKind.OpenBrace))
        {
            Advance();
            while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
            {
                if (Is(SyntaxKind.EffectsKeyword))
                {
                    Advance();
                    effects = ParseEffectClass();
                }
                else
                {
                    _diagnostics.ReportError("AOL2004",
                        $"'{Current.Text}' is not a supported capability member yet (only 'effects' is implemented)", Current.Span);
                    Advance();
                }
            }
            Expect(SyntaxKind.CloseBrace, "to close the capability body");
        }

        return new CapabilityDecl(isPublic, name, parameters, returnType, effects, ConsumeDocCommentBefore(), SpanTo(start));
    }

    private EffectClass ParseEffectClass()
    {
        string text = ParseQualifiedName();
        return text switch
        {
            "none" => EffectClass.None,
            "read.internal" => EffectClass.ReadInternal,
            "read.external" => EffectClass.ReadExternal,
            "write.internal" => EffectClass.WriteInternal,
            "write.external" => EffectClass.WriteExternal,
            _ => Unknown(text),
        };

        EffectClass Unknown(string t)
        {
            _diagnostics.ReportError("AOL2005", $"Unknown effect class '{t}'", Current.Span);
            return EffectClass.None;
        }
    }

    private List<ParameterDecl> ParseParameterList()
    {
        var parameters = new List<ParameterDecl>();
        if (Is(SyntaxKind.CloseParen)) return parameters;
        parameters.Add(ParseParameter());
        while (Is(SyntaxKind.Comma)) { Advance(); parameters.Add(ParseParameter()); }
        return parameters;
    }

    private ParameterDecl ParseParameter()
    {
        string name = Expect(SyntaxKind.Identifier, "as parameter name").Text;
        Expect(SyntaxKind.Colon, "after parameter name");
        var type = ParseTypeRef();
        Expr? def = null;
        if (Is(SyntaxKind.Equals)) { Advance(); def = ParseExpression(); }
        return new ParameterDecl(name, type, def);
    }

    // ----- trait -----

    private TraitDecl ParseTraitDecl()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.TraitKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as trait name").Text;
        Expect(SyntaxKind.OpenBrace, "to start the trait body");
        ModelBinding? model = null;
        var autonomy = new List<AutonomyRule>();
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (Is(SyntaxKind.ModelKeyword)) { Advance(); model = ParseModelBinding(); }
            else if (Is(SyntaxKind.AutonomyKeyword)) { Advance(); autonomy = ParseAutonomyBlock(); }
            else
            {
                _diagnostics.ReportError("AOL2023", $"'{Current.Text}' is not supported in a trait (expected 'model' or 'autonomy')", Current.Span);
                Advance();
            }
        }
        Expect(SyntaxKind.CloseBrace, "to close the trait body");
        return new TraitDecl(name, model, autonomy, SpanTo(start));
    }

    // ----- agent -----

    private AgentDecl ParseAgentDecl(bool isPublic)
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.AgentKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as agent name").Text;

        string? extendsAgent = null;
        if (Is(SyntaxKind.ExtendsKeyword)) { Advance(); extendsAgent = Expect(SyntaxKind.Identifier, "after 'extends'").Text; }

        var traits = new List<string>();
        if (Is(SyntaxKind.WithKeyword))
        {
            Advance();
            traits.Add(Expect(SyntaxKind.Identifier, "as trait name").Text);
            while (Is(SyntaxKind.Comma)) { Advance(); traits.Add(Expect(SyntaxKind.Identifier, "as trait name").Text); }
        }

        Expect(SyntaxKind.OpenBrace, "to start the agent body");

        Expr? role = null;
        var provides = new List<string>();
        var uses = new List<string>();
        ModelBinding? model = null;
        var autonomy = new List<AutonomyRule>();
        var profiles = new List<AgentProfileDecl>();

        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            switch (Current.Kind)
            {
                case SyntaxKind.ProfileKeyword:
                    profiles.Add(ParseAgentProfile());
                    break;
                case SyntaxKind.RoleKeyword:
                    Advance();
                    role = ParseExpression();
                    break;
                case SyntaxKind.ProvidesKeyword:
                    Advance();
                    provides.Add(Expect(SyntaxKind.Identifier, "as a provided capability").Text);
                    while (Is(SyntaxKind.Comma)) { Advance(); provides.Add(Expect(SyntaxKind.Identifier, "as a provided capability").Text); }
                    break;
                case SyntaxKind.UsesKeyword:
                    Advance();
                    uses.Add(Expect(SyntaxKind.Identifier, "as a used capability or tool").Text);
                    while (Is(SyntaxKind.Comma)) { Advance(); uses.Add(Expect(SyntaxKind.Identifier, "as a used capability or tool").Text); }
                    break;
                case SyntaxKind.ModelKeyword:
                    Advance();
                    model = ParseModelBinding();
                    break;
                case SyntaxKind.AutonomyKeyword:
                    Advance();
                    autonomy = ParseAutonomyBlock();
                    break;
                default:
                    _diagnostics.ReportError("AOL2006",
                        $"'{Current.Text}' is not a supported agent member yet (context/behavior are not implemented)", Current.Span);
                    Advance();
                    break;
            }
        }
        Expect(SyntaxKind.CloseBrace, "to close the agent body");

        return new AgentDecl(isPublic, name, extendsAgent, traits, role, provides, uses, model, autonomy, profiles,
            ConsumeDocCommentBefore(), SpanTo(start));
    }

    private ModelBinding ParseModelBinding()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.OpenBrace, "to start the model block");
        var requirements = new List<ModelRequirement>();
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            ModelRequirementKind kind;
            if (Is(SyntaxKind.RequireKeyword)) kind = ModelRequirementKind.Require;
            else if (Is(SyntaxKind.PreferKeyword)) kind = ModelRequirementKind.Prefer;
            else
            {
                _diagnostics.ReportError("AOL2007", "Expected 'require' or 'prefer' in a model block", Current.Span);
                Advance();
                continue;
            }
            int rStart = Current.Span.Start;
            Advance();
            string reqName = Expect(SyntaxKind.Identifier, "as the model requirement name").Text;
            Expr? value = null;
            if (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.RequireKeyword) && !Is(SyntaxKind.PreferKeyword) && !Is(SyntaxKind.Semicolon))
                value = ParseComparisonTail(reqName, rStart);
            if (Is(SyntaxKind.Semicolon)) Advance();
            requirements.Add(new ModelRequirement(kind, reqName, value, SpanTo(rStart)));
        }
        Expect(SyntaxKind.CloseBrace, "to close the model block");
        return new ModelBinding(requirements, SpanTo(start));
    }

    /// <summary>Parses the rest of a loose clause like <c>contextWindow &gt;= 128k tokens</c> as one expression.</summary>
    private Expr ParseComparisonTail(string subjectName, int start)
    {
        var subject = new IdentifierExpr(subjectName, SpanTo(start));
        if (Current.Kind is SyntaxKind.Greater or SyntaxKind.GreaterEquals or SyntaxKind.Less or SyntaxKind.LessEquals
            or SyntaxKind.EqualsEquals)
        {
            var op = TokenToBinaryOperator(Advance().Kind);
            var rhs = ParseAdditive();
            return new BinaryExpr(op, subject, rhs, SpanTo(start));
        }
        return subject;
    }

    private List<AutonomyRule> ParseAutonomyBlock()
    {
        Expect(SyntaxKind.OpenBrace, "to start the autonomy block");
        var rules = new List<AutonomyRule>();
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            int start = Current.Span.Start;
            AutonomyVerdict verdict;
            if (Is(SyntaxKind.AllowKeyword)) verdict = AutonomyVerdict.Allow;
            else if (Is(SyntaxKind.DenyKeyword)) verdict = AutonomyVerdict.Deny;
            else if (Is(SyntaxKind.RequireKeyword) && PeekAt(1).Kind == SyntaxKind.ApprovalKeyword)
            {
                verdict = AutonomyVerdict.RequireApproval;
                Advance(); // 'require'; the common Advance() below consumes 'approval'
            }
            else
            {
                _diagnostics.ReportError("AOL2008", "Expected 'allow', 'deny' or 'require approval' in a rule block", Current.Span);
                Advance();
                continue;
            }
            Advance();

            var actionTokens = new System.Text.StringBuilder();
            while (!Is(SyntaxKind.WhereKeyword) && !Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile)
                   && !(Is(SyntaxKind.AllowKeyword) || Is(SyntaxKind.DenyKeyword) || Is(SyntaxKind.RequireKeyword)))
            {
                if (actionTokens.Length > 0) actionTokens.Append(' ');
                actionTokens.Append(Advance().Text);
            }

            Expr? where = null;
            if (Is(SyntaxKind.WhereKeyword)) { Advance(); where = ParseExpression(); }

            rules.Add(new AutonomyRule(verdict, actionTokens.ToString(), where, SpanTo(start)));
        }
        Expect(SyntaxKind.CloseBrace, "to close the autonomy block");
        return rules;
    }

    // ----- agent profile, reactions, policy -----

    private AgentProfileDecl ParseAgentProfile()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.ProfileKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as profile name").Text;
        Expect(SyntaxKind.OpenBrace, "to start the profile body");
        ModelBinding? model = null;
        var autonomy = new List<AutonomyRule>();
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (Is(SyntaxKind.ModelKeyword)) { Advance(); model = ParseModelBinding(); }
            else if (Is(SyntaxKind.AutonomyKeyword)) { Advance(); autonomy = ParseAutonomyBlock(); }
            else
            {
                _diagnostics.ReportError("AOL2020", $"'{Current.Text}' is not supported in a profile (expected 'model' or 'autonomy')", Current.Span);
                Advance();
            }
        }
        Expect(SyntaxKind.CloseBrace, "to close the profile body");
        return new AgentProfileDecl(name, model, autonomy, SpanTo(start));
    }

    private PolicyDecl ParsePolicy()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.PolicyKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as policy name").Text;
        Expect(SyntaxKind.OpenBrace, "to start the policy body");
        var rules = new List<AutonomyRule>();
        AttemptsLimitDecl? attemptsLimit = null;
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (IsAttemptsLimitStart())
            {
                var parsed = ParseAttemptsLimit();
                if (attemptsLimit is not null)
                    _diagnostics.ReportError("AOL3055", $"Policy '{name}' declares 'attempts max' more than once", parsed.Span);
                else
                    attemptsLimit = parsed;
            }
            else if (Is(SyntaxKind.AllowKeyword) || Is(SyntaxKind.DenyKeyword)
                     || (Is(SyntaxKind.RequireKeyword) && PeekAt(1).Kind == SyntaxKind.ApprovalKeyword))
            {
                rules.Add(ParseSingleAutonomyRule());
            }
            else
            {
                _diagnostics.ReportError("AOL2008", "Expected 'allow', 'deny' or 'require approval' in a rule block", Current.Span);
                Advance();
            }
        }
        Expect(SyntaxKind.CloseBrace, "to close the policy body");
        return new PolicyDecl(name, rules, SpanTo(start), attemptsLimit);
    }

    private bool IsAttemptsLimitStart() =>
        Is(SyntaxKind.Identifier) && Current.Text == "attempts"
        && PeekAt(1).Kind == SyntaxKind.Identifier && PeekAt(1).Text == "max";

    private AttemptsLimitDecl ParseAttemptsLimit()
    {
        int start = Current.Span.Start;
        Advance(); // 'attempts'
        Advance(); // 'max'
        var negative = false;
        if (Is(SyntaxKind.Minus))
        {
            negative = true;
            Advance();
        }
        var number = Expect(SyntaxKind.IntLiteral, "as the maximum attempts after 'attempts max'");
        long raw = number.Value switch
        {
            long value => value,
            int value => value,
            _ => 0,
        };
        if (negative) raw = -raw;
        if (raw is < int.MinValue or > int.MaxValue)
        {
            _diagnostics.ReportError("AOL3054", $"Attempt limit must be a whole number from 1 to {int.MaxValue}, found {raw}", SpanTo(start));
            raw = 0;
        }
        return new AttemptsLimitDecl((int)raw, SpanTo(start));
    }

    private AutonomyRule ParseSingleAutonomyRule()
    {
        int start = Current.Span.Start;
        AutonomyVerdict verdict;
        if (Is(SyntaxKind.AllowKeyword)) verdict = AutonomyVerdict.Allow;
        else if (Is(SyntaxKind.DenyKeyword)) verdict = AutonomyVerdict.Deny;
        else
        {
            verdict = AutonomyVerdict.RequireApproval;
            Advance(); // 'require'; the Advance() below consumes 'approval'
        }
        Advance();

        var actionTokens = new System.Text.StringBuilder();
        while (!Is(SyntaxKind.WhereKeyword) && !Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile)
               && !(Is(SyntaxKind.AllowKeyword) || Is(SyntaxKind.DenyKeyword) || Is(SyntaxKind.RequireKeyword))
               && !IsAttemptsLimitStart())
        {
            if (actionTokens.Length > 0) actionTokens.Append(' ');
            actionTokens.Append(Advance().Text);
        }

        Expr? where = null;
        if (Is(SyntaxKind.WhereKeyword)) { Advance(); where = ParseExpression(); }

        return new AutonomyRule(verdict, actionTokens.ToString(), where, SpanTo(start));
    }

    private ReactionDecl ParseReaction()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.OnKeyword, "");
        var eventType = new System.Text.StringBuilder(Expect(SyntaxKind.Identifier, "as the event type").Text);
        while (Is(SyntaxKind.Dot))
        {
            Advance();
            if (Is(SyntaxKind.Star)) { Advance(); eventType.Append(".*"); }
            else eventType.Append('.').Append(Expect(SyntaxKind.Identifier, "in the event type").Text);
        }

        Expr? where = null;
        if (Is(SyntaxKind.WhereKeyword)) { Advance(); where = ParseExpression(); }

        Expect(SyntaxKind.OpenBrace, "to start the reaction body");
        var commands = new List<CommandStmt>();
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
            commands.Add(ParseCommand());
        Expect(SyntaxKind.CloseBrace, "to close the reaction body");
        return new ReactionDecl(eventType.ToString(), where, commands, SpanTo(start));
    }

    private bool OnSameLineAsPrevious() => _pos > 0 && Current.Span.Line == _tokens[_pos - 1].Span.Line;

    private CommandStmt ParseCommand()
    {
        int start = Current.Span.Start;
        switch (Current.Kind)
        {
            case SyntaxKind.SwitchKeyword:
            {
                Advance();
                string agent = Expect(SyntaxKind.Identifier, "as the agent to switch").Text;
                Expect(SyntaxKind.ToKeyword, "after the agent");
                Expect(SyntaxKind.ProfileKeyword, "after 'to' (expected 'to profile <name>')");
                string profile = Expect(SyntaxKind.Identifier, "as the profile name").Text;
                return new CommandStmt("switch", [agent, profile], SpanTo(start));
            }
            case SyntaxKind.NotifyKeyword:
            {
                Advance();
                return new CommandStmt("notify", [Expect(SyntaxKind.Identifier, "as who to notify").Text], SpanTo(start));
            }
            case SyntaxKind.ActivateKeyword:
            {
                Advance();
                return new CommandStmt("activate", [Expect(SyntaxKind.Identifier, "as the objective to activate").Text], SpanTo(start));
            }
            case SyntaxKind.AssignKeyword:
            {
                Advance();
                string work = Expect(SyntaxKind.Identifier, "as the work item to assign").Text;
                Expect(SyntaxKind.ToKeyword, "after the work item");
                string agent = Expect(SyntaxKind.Identifier, "as the agent to assign to").Text;
                return new CommandStmt("assign", [work, agent], SpanTo(start));
            }
            case SyntaxKind.CancelKeyword:
            case SyntaxKind.SuspendKeyword:
            case SyntaxKind.ResumeKeyword:
            case SyntaxKind.ReoptimizeKeyword:
            {
                string kind = Advance().Text;
                var args = new List<string>();
                if (Is(SyntaxKind.Identifier) && OnSameLineAsPrevious()) args.Add(Advance().Text);
                return new CommandStmt(kind, args, SpanTo(start));
            }
            case SyntaxKind.Identifier when Current.Text == "request":
            {
                Advance();
                if (Is(SyntaxKind.Identifier) && Current.Text == "revision") Advance();
                else _diagnostics.ReportError("AOL2021", "Expected 'request revision of <work item>'", Current.Span);
                if (Is(SyntaxKind.Identifier) && Current.Text == "of") Advance();
                else _diagnostics.ReportError("AOL2021", "Expected 'of' in 'request revision of <work item>'", Current.Span);
                return new CommandStmt("request revision", [Expect(SyntaxKind.Identifier, "as the work item").Text], SpanTo(start));
            }
            default:
                _diagnostics.ReportError("AOL2021",
                    $"'{Current.Text}' is not a supported command (switch/notify/activate/assign/cancel/suspend/resume/reoptimize/request revision)", Current.Span);
                Advance();
                return new CommandStmt("error", [], SpanTo(start));
        }
    }

    // ----- evaluator -----

    private EvaluatorDecl ParseEvaluatorDecl(bool isPublic)
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.EvaluatorKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as evaluator name").Text;
        Expect(SyntaxKind.OpenParen, "to start the parameter list");
        var parameters = ParseParameterList();
        Expect(SyntaxKind.CloseParen, "to close the parameter list");
        Expect(SyntaxKind.Arrow, "before the evaluator's return type");
        var returnType = ParseTypeRef();

        var kind = EvaluatorKind.Extension;
        string? host = null, implementation = null;
        var effects = EffectClass.None;
        Expr? rubric = null;
        ModelBinding? model = null;

        if (Is(SyntaxKind.ImplementedKeyword))
        {
            Advance();
            Expect(SyntaxKind.ByKeyword, "after 'implemented'");
            host = Expect(SyntaxKind.Identifier, "as the extension host (e.g. dotnet)").Text;
            implementation = Expect(SyntaxKind.StringLiteral, "as the implementation name").Value as string;
            if (Is(SyntaxKind.EffectsKeyword)) { Advance(); effects = ParseEffectClass(); }
        }
        else if (Is(SyntaxKind.JudgedKeyword))
        {
            kind = EvaluatorKind.Model;
            Advance();
            Expect(SyntaxKind.ByKeyword, "after 'judged'");
            Expect(SyntaxKind.ModelKeyword, "after 'judged by'");
            Expect(SyntaxKind.OpenBrace, "to start the judged-by-model block");
            while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
            {
                if (Is(SyntaxKind.RubricKeyword))
                {
                    Advance();
                    Expect(SyntaxKind.Equals, "after 'rubric'");
                    rubric = ParseExpression();
                }
                else if (Is(SyntaxKind.ModelKeyword))
                {
                    Advance();
                    model = ParseModelBinding();
                }
                else
                {
                    _diagnostics.ReportError("AOL2018", $"'{Current.Text}' is not supported in a judged-by-model block (expected 'rubric' or 'model')", Current.Span);
                    Advance();
                }
            }
            Expect(SyntaxKind.CloseBrace, "to close the judged-by-model block");
        }
        else
        {
            _diagnostics.ReportError("AOL2019", "An evaluator needs 'implemented by <host> \"...\"' or 'judged by model { ... }'", Current.Span);
        }

        return new EvaluatorDecl(isPublic, name, parameters, returnType, kind, host, implementation, effects, rubric, model,
            ConsumeDocCommentBefore(), SpanTo(start));
    }

    // ----- contract (quality gates) -----

    private ContractDecl ParseContractDecl(bool isPublic)
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.ContractKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as contract name").Text;

        var parameters = new List<ParameterDecl>();
        if (Is(SyntaxKind.OpenParen))
        {
            Advance();
            parameters = ParseParameterList();
            Expect(SyntaxKind.CloseParen, "to close the contract's parameter list");
        }

        Expect(SyntaxKind.ForKeyword, "after the contract name (expected 'for <SubjectType>')");
        var subject = ParseTypeRef();
        Expect(SyntaxKind.OpenBrace, "to start the contract body");

        var criteria = new List<CriterionDecl>();
        var remediation = new List<RemediationStep>();
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (Is(SyntaxKind.RequireKeyword) || Is(SyntaxKind.AdviseKeyword))
                criteria.Add(ParseCriterion());
            else if (Is(SyntaxKind.RemediateKeyword))
                remediation.AddRange(ParseRemediateBlock());
            else
            {
                _diagnostics.ReportError("AOL2016",
                    $"'{Current.Text}' is not a supported contract member yet (calibrated/fallback/inconclusive/audit are not implemented)", Current.Span);
                Advance();
            }
        }
        Expect(SyntaxKind.CloseBrace, "to close the contract body");
        return new ContractDecl(isPublic, name, parameters, subject, criteria, remediation, ConsumeDocCommentBefore(), SpanTo(start));
    }

    private CriterionDecl ParseCriterion()
    {
        int start = Current.Span.Start;
        bool mandatory = Is(SyntaxKind.RequireKeyword);
        Advance();
        var check = ParseExpression();

        string? independence = null;
        if (Is(SyntaxKind.IndependentKeyword))
        {
            Advance();
            if (Is(SyntaxKind.ByKeyword))
            {
                Advance();
                independence = "by " + Expect(SyntaxKind.Identifier, "after 'independent by'").Text;
            }
            else
            {
                independence = Expect(SyntaxKind.Identifier, "after 'independent' (expected a level such as L2, or 'by <modelFamily|provider|human>')").Text;
            }
        }
        return new CriterionDecl(mandatory, check, independence, SpanTo(start));
    }

    private static readonly HashSet<string> RemediationStepWords = ["revise", "retry", "escalate", "reassign", "request", "fail"];

    private List<RemediationStep> ParseRemediateBlock()
    {
        Expect(SyntaxKind.RemediateKeyword, "");
        Expect(SyntaxKind.OpenBrace, "to start the remediate block");
        var steps = new List<RemediationStep>();
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (Is(SyntaxKind.Semicolon)) { Advance(); continue; }
            int start = Current.Span.Start;
            if (!Is(SyntaxKind.Identifier) || !RemediationStepWords.Contains(Current.Text))
            {
                _diagnostics.ReportError("AOL2017", $"'{Current.Text}' is not a remediation step (revise, retry, escalate model, reassign, request waiver/human review, fail)", Current.Span);
                Advance();
                continue;
            }

            string word = Advance().Text;
            string kind = word;
            string? role = null;
            if (word == "escalate")
            {
                Expect(SyntaxKind.ModelKeyword, "after 'escalate'");
                kind = "escalate model";
            }
            else if (word == "request")
            {
                string what = Expect(SyntaxKind.Identifier, "after 'request' (expected 'waiver' or 'human')").Text;
                if (what == "waiver")
                {
                    kind = "request waiver";
                    Expect(SyntaxKind.FromKeyword, "after 'request waiver'");
                    role = Expect(SyntaxKind.Identifier, "as the role that may grant the waiver").Text;
                }
                else if (what == "human")
                {
                    kind = "request human review";
                    if (Is(SyntaxKind.Identifier) && Current.Text == "review") Advance();
                }
                else _diagnostics.ReportError("AOL2017", $"Unknown request kind '{what}'", Current.Span);
            }

            int? max = null;
            if (Is(SyntaxKind.Identifier) && Current.Text == "max")
            {
                Advance();
                max = Expect(SyntaxKind.IntLiteral, "after 'max'").Value is long n ? (int)n : null;
            }
            steps.Add(new RemediationStep(kind, max, role, SpanTo(start)));
        }
        Expect(SyntaxKind.CloseBrace, "to close the remediate block");
        return steps;
    }

    // ----- workspace & command (ADR-0058) -----

    private WorkspaceDecl ParseWorkspaceDecl(bool isPublic)
    {
        int start = Current.Span.Start;
        Advance(); // contextual 'workspace'
        string name = Expect(SyntaxKind.Identifier, "as workspace name").Text;
        Expect(SyntaxKind.OpenBrace, "to start the workspace body");

        WorkspaceSourceDecl? source = null;
        string? image = null;
        WorkspaceLimitsDecl? limits = null;

        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (Is(SyntaxKind.Semicolon)) { Advance(); continue; }
            if (Is(SyntaxKind.Identifier) && Current.Text == "source")
            {
                int srcStart = Current.Span.Start;
                Advance();
                string kindText = Expect(SyntaxKind.Identifier, "after 'source' (expected 'git' or 'folder')").Text;
                if (kindText == "git")
                {
                    string url = Expect(SyntaxKind.StringLiteral, "as git repository URL").Value as string ?? "";
                    string? commit = null;
                    if (Is(SyntaxKind.AtKeyword))
                    {
                        Advance();
                        if (Is(SyntaxKind.Identifier) && Current.Text == "commit") Advance();
                        else _diagnostics.ReportError("AOL2025", "Expected 'commit' after 'at' in workspace git source", Current.Span);
                        commit = Expect(SyntaxKind.StringLiteral, "as pinned git commit SHA").Value as string ?? "";
                    }
                    source = new WorkspaceSourceDecl(WorkspaceSourceKind.Git, url, commit, SpanTo(srcStart));
                }
                else if (kindText == "folder")
                {
                    string path = Expect(SyntaxKind.StringLiteral, "as workspace folder path").Value as string ?? "";
                    source = new WorkspaceSourceDecl(WorkspaceSourceKind.Folder, path, null, SpanTo(srcStart));
                }
                else
                {
                    _diagnostics.ReportError("AOL2025", $"Unsupported workspace source kind '{kindText}' (expected 'git' or 'folder')", Current.Span);
                }
            }
            else if (Is(SyntaxKind.Identifier) && Current.Text == "image")
            {
                Advance();
                image = Expect(SyntaxKind.StringLiteral, "as container image reference").Value as string ?? "";
            }
            else if (Is(SyntaxKind.Identifier) && Current.Text == "limits")
            {
                limits = ParseWorkspaceLimits();
            }
            else
            {
                _diagnostics.ReportError("AOL2026", $"'{Current.Text}' is not a supported workspace member (expected 'source', 'image' or 'limits')", Current.Span);
                Advance();
            }
        }

        Expect(SyntaxKind.CloseBrace, "to close the workspace body");
        return new WorkspaceDecl(isPublic, name, source, image, limits, ConsumeDocCommentBefore(), SpanTo(start));
    }

    private WorkspaceLimitsDecl ParseWorkspaceLimits()
    {
        int start = Current.Span.Start;
        Advance(); // 'limits'
        Expect(SyntaxKind.OpenBrace, "to start workspace limits");
        Expr? memory = null, disk = null, files = null;
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (Is(SyntaxKind.Comma) || Is(SyntaxKind.Semicolon)) { Advance(); continue; }
            string key = Current.Text;
            if (Is(SyntaxKind.Identifier) && key is "memory" or "disk" or "files")
            {
                Advance();
                var value = ParseExpression();
                switch (key)
                {
                    case "memory": memory = value; break;
                    case "disk": disk = value; break;
                    case "files": files = value; break;
                }
            }
            else
            {
                _diagnostics.ReportError("AOL2027", $"Unknown workspace limit '{Current.Text}' (expected 'memory', 'disk' or 'files')", Current.Span);
                Advance();
            }
        }
        Expect(SyntaxKind.CloseBrace, "to close workspace limits");
        return new WorkspaceLimitsDecl(memory, disk, files, SpanTo(start));
    }

    private CommandDecl ParseCommandDecl(bool isPublic)
    {
        int start = Current.Span.Start;
        Advance(); // contextual 'command'
        string name = Expect(SyntaxKind.Identifier, "as command name").Text;
        Expect(SyntaxKind.InKeyword, "after command name (expected 'in <Workspace>')");
        string workspaceName = Expect(SyntaxKind.Identifier, "as workspace name").Text;
        Expect(SyntaxKind.OpenBrace, "to start the command body");

        Expr? run = null;
        var parameters = new List<CommandParameterDecl>();
        Expr? hosts = null;
        Expr? timeout = null;
        CommandLimitsDecl? limits = null;

        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (Is(SyntaxKind.Semicolon)) { Advance(); continue; }
            if (Is(SyntaxKind.Identifier) && Current.Text == "run")
            {
                Advance();
                run = ParseExpression();
            }
            else if (Is(SyntaxKind.Identifier) && Current.Text == "parameter")
            {
                int pStart = Current.Span.Start;
                Advance();
                string paramName = Expect(SyntaxKind.Identifier, "as command parameter name").Text;
                TypeRef? paramType = null;
                if (Is(SyntaxKind.Colon))
                {
                    Advance();
                    paramType = ParseTypeRef();
                }
                string? pattern = null;
                if (Is(SyntaxKind.Identifier) && Current.Text == "matching")
                {
                    Advance();
                    pattern = Expect(SyntaxKind.StringLiteral, "as parameter pattern regex").Value as string ?? "";
                }
                parameters.Add(new CommandParameterDecl(paramName, paramType, pattern, SpanTo(pStart)));
            }
            else if (Is(SyntaxKind.Identifier) && Current.Text == "hosts")
            {
                Advance();
                hosts = ParseExpression();
            }
            else if (Is(SyntaxKind.Identifier) && Current.Text == "timeout")
            {
                Advance();
                timeout = ParseExpression();
            }
            else if (Is(SyntaxKind.Identifier) && Current.Text == "limits")
            {
                limits = ParseCommandLimits();
            }
            else
            {
                _diagnostics.ReportError("AOL2028", $"'{Current.Text}' is not a supported command member (expected 'run', 'parameter', 'hosts', 'timeout' or 'limits')", Current.Span);
                Advance();
            }
        }

        Expect(SyntaxKind.CloseBrace, "to close the command body");
        return new CommandDecl(isPublic, name, workspaceName, run, parameters, hosts, timeout, limits, ConsumeDocCommentBefore(), SpanTo(start));
    }

    private CommandLimitsDecl ParseCommandLimits()
    {
        int start = Current.Span.Start;
        Advance(); // 'limits'
        Expect(SyntaxKind.OpenBrace, "to start command limits");
        Expr? cpu = null, memory = null, output = null, timeout = null;
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (Is(SyntaxKind.Comma) || Is(SyntaxKind.Semicolon)) { Advance(); continue; }
            string key = Current.Text;
            if ((Is(SyntaxKind.Identifier) && key is "cpu" or "memory" or "timeout") || Is(SyntaxKind.OutputKeyword))
            {
                Advance();
                var value = ParseExpression();
                switch (key)
                {
                    case "cpu": cpu = value; break;
                    case "memory": memory = value; break;
                    case "output": output = value; break;
                    case "timeout": timeout = value; break;
                }
            }
            else
            {
                _diagnostics.ReportError("AOL2029", $"Unknown command limit '{Current.Text}' (expected 'cpu', 'memory', 'output' or 'timeout')", Current.Span);
                Advance();
            }
        }
        Expect(SyntaxKind.CloseBrace, "to close command limits");
        return new CommandLimitsDecl(cpu, memory, output, timeout, SpanTo(start));
    }

    // ----- application -----

    private ApplicationDecl ParseApplicationDecl(bool isPublic)
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.ApplicationKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as application name").Text;
        Expect(SyntaxKind.OpenBrace, "to start the application body");

        var inputs = new List<InputDecl>();
        var outputs = new List<OutputDecl>();
        var configs = new List<ConfigDecl>();
        BudgetDecl? budget = null;
        var spaces = new List<SpaceDecl>();
        var objectives = new List<ObjectiveDecl>();
        var reactions = new List<ReactionDecl>();
        var policies = new List<PolicyDecl>();
        var requires = new List<RequiresDecl>();
        AttemptsLimitDecl? attemptsLimit = null;

        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (IsAttemptsLimitStart())
            {
                var parsed = ParseAttemptsLimit();
                if (attemptsLimit is not null)
                    _diagnostics.ReportError("AOL3055", $"Application '{name}' declares 'attempts max' more than once", parsed.Span);
                else
                    attemptsLimit = parsed;
                continue;
            }

            switch (Current.Kind)
            {
                case SyntaxKind.OnKeyword:
                    reactions.Add(ParseReaction());
                    break;
                case SyntaxKind.PolicyKeyword:
                    policies.Add(ParsePolicy());
                    break;
                case SyntaxKind.RequiresKeyword:
                    requires.Add(ParseRequiresDecl());
                    break;
                case SyntaxKind.InputKeyword:
                    inputs.Add(ParseInputDecl());
                    break;
                case SyntaxKind.OutputKeyword:
                    outputs.Add(ParseOutputDecl());
                    break;
                case SyntaxKind.ConfigKeyword:
                    configs.Add(ParseConfigDecl());
                    break;
                case SyntaxKind.BudgetKeyword:
                    budget = ParseBudgetDecl();
                    break;
                case SyntaxKind.SpaceKeyword:
                    spaces.Add(ParseSpaceDecl());
                    break;
                case SyntaxKind.ObjectiveKeyword:
                    objectives.Add(ParseObjectiveDecl());
                    break;
                default:
                    _diagnostics.ReportError("AOL2009",
                        $"'{Current.Text}' is not a supported application member yet (context is not implemented)", Current.Span);
                    Advance();
                    break;
            }
        }
        Expect(SyntaxKind.CloseBrace, "to close the application body");

        return new ApplicationDecl(name, inputs, outputs, configs, budget, spaces, objectives, reactions, policies, requires,
            ConsumeDocCommentBefore(), SpanTo(start), attemptsLimit);
    }

    private RequiresDecl ParseRequiresDecl()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.RequiresKeyword, "");

        if (Is(SyntaxKind.RoleKeyword))
        {
            Advance();
            string roleName = Expect(SyntaxKind.Identifier, "as a role name").Text;
            return new RequiresDecl(RequiresKind.Role, roleName, null, SpanTo(start));
        }

        string kindWord = Expect(SyntaxKind.Identifier, "after 'requires' (expected 'source' or 'role')").Text;
        if (kindWord != "source")
            _diagnostics.ReportError("AOL2024", $"Expected 'source' or 'role' after 'requires', found '{kindWord}'", Current.Span);

        string name = Expect(SyntaxKind.Identifier, "as the required source's binding name").Text;
        Expect(SyntaxKind.Colon, "after the binding name");
        var type = ParseTypeRef();
        return new RequiresDecl(RequiresKind.Source, name, type, SpanTo(start));
    }

    private InputDecl ParseInputDecl()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.InputKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as input name").Text;
        Expect(SyntaxKind.Colon, "after input name");
        var type = ParseTypeRef();
        Expr? def = null;
        if (Is(SyntaxKind.Equals)) { Advance(); def = ParseExpression(); }
        return new InputDecl(name, type, def, SpanTo(start));
    }

    private OutputDecl ParseOutputDecl()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.OutputKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as output name").Text;
        Expect(SyntaxKind.Colon, "after output name (expected 'output name: Type' or 'output name = expr')");
        var type = ParseTypeRef();
        Expr value = new IdentifierExpr(name, Current.Span);
        if (Is(SyntaxKind.Equals)) { Advance(); value = ParseExpression(); }
        return new OutputDecl(name, type, value, SpanTo(start));
    }

    private ConfigDecl ParseConfigDecl()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.ConfigKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as config name").Text;
        Expect(SyntaxKind.Colon, "after config name");
        var type = ParseTypeRef();
        Expr? def = null;
        if (Is(SyntaxKind.Equals)) { Advance(); def = ParseExpression(); }
        return new ConfigDecl(name, type, def, SpanTo(start));
    }

    private BudgetDecl ParseBudgetDecl()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.BudgetKeyword, "");
        Expect(SyntaxKind.OpenBrace, "to start the budget block");
        var limits = new List<BudgetLimit>();
        Expr? warnAt = null;
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (Is(SyntaxKind.WarnKeyword))
            {
                Advance();
                Expect(SyntaxKind.AtKeyword, "after 'warn'");
                warnAt = ParseExpression();
                continue;
            }
            int lStart = Current.Span.Start;
            int lLine = Current.Span.Line;
            if (!Is(SyntaxKind.Identifier))
            {
                Expect(SyntaxKind.Identifier, "as a budget dimension"); // reports AOL2001
                SkipRestOfBudgetLimit(lLine); // consumes at least this token
                continue;
            }
            string dimension = Advance().Text;
            if (Current.Kind is not (SyntaxKind.LessEquals or SyntaxKind.GreaterEquals))
            {
                _diagnostics.ReportError("AOL2010", "Expected '<=' or '>=' after a budget dimension", Current.Span);
                SkipRestOfBudgetLimit(lLine); // the dimension was consumed, so this pass has moved on
                continue;
            }
            bool isUpperBound = Advance().Kind == SyntaxKind.LessEquals;
            var limit = ParseExpression();
            limits.Add(new BudgetLimit(dimension, isUpperBound, limit, SpanTo(lStart)));
        }
        Expect(SyntaxKind.CloseBrace, "to close the budget block");
        return new BudgetDecl(limits, warnAt, SpanTo(start));
    }

    /// <summary>
    /// Skips the rest of a malformed budget limit that started on <paramref name="limitLine"/>, so that one
    /// bad line gives one error and the loop in <see cref="ParseBudgetDecl"/> always moves on. Stops before
    /// <c>}</c>, end of file, <c>warn</c>, a dimension followed by <c>&lt;=</c> or <c>&gt;=</c>, or the first
    /// token on a later line: each of those can start the next limit.
    /// </summary>
    private void SkipRestOfBudgetLimit(int limitLine)
    {
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile) && !Is(SyntaxKind.WarnKeyword)
               && Current.Span.Line == limitLine
               && !(Is(SyntaxKind.Identifier) && PeekAt(1).Kind is SyntaxKind.LessEquals or SyntaxKind.GreaterEquals))
        {
            Advance();
        }
    }

    private SpaceDecl ParseSpaceDecl()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.SpaceKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as space name").Text;
        string pattern = Expect(SyntaxKind.Identifier, "as the space's collaboration pattern").Text;
        Expect(SyntaxKind.OpenBrace, "to start the space body");
        var members = new List<string>();
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (Is(SyntaxKind.MembersKeyword))
            {
                Advance();
                members.Add(Expect(SyntaxKind.Identifier, "as a space member").Text);
                while (Is(SyntaxKind.Comma)) { Advance(); members.Add(Expect(SyntaxKind.Identifier, "as a space member").Text); }
            }
            else
            {
                _diagnostics.ReportError("AOL2011", "Only 'members' is implemented inside a space body so far", Current.Span);
                Advance();
            }
        }
        Expect(SyntaxKind.CloseBrace, "to close the space body");
        return new SpaceDecl(name, pattern, members, SpanTo(start));
    }

    private ObjectiveDecl ParseObjectiveDecl()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.ObjectiveKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as objective name").Text;
        var kind = Expect(SyntaxKind.Identifier, "as the objective's kind (achievement/maintenance/optimization/reactive)").Text switch
        {
            "achievement" => ObjectiveKind.Achievement,
            "maintenance" => ObjectiveKind.Maintenance,
            "optimization" => ObjectiveKind.Optimization,
            "reactive" => ObjectiveKind.Reactive,
            var other => UnknownKind(other),
        };
        Expect(SyntaxKind.OpenBrace, "to start the objective body");

        var workItems = new List<WorkDecl>();
        OutcomeDecl? outcome = null;
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (Is(SyntaxKind.WorkKeyword))
                workItems.Add(ParseWorkDecl());
            else if (Is(SyntaxKind.OutcomeKeyword))
            {
                var outcomeStart = Current.Span.Start;
                if (outcome is not null)
                    _diagnostics.ReportError("AOL2030", $"Objective '{name}' can declare only one outcome", Current.Span);
                Advance();
                string outName = Expect(SyntaxKind.Identifier, "as outcome name").Text;
                Expect(SyntaxKind.Equals, "after outcome name");
                var value = ParseExpression();
                Expr? accept = null;
                if (Is(SyntaxKind.AcceptKeyword))
                {
                    Advance();
                    accept = ParseExpression();
                }
                outcome = new OutcomeDecl(outName, value, accept, SpanTo(outcomeStart));
            }
            else
            {
                _diagnostics.ReportError("AOL2012",
                    $"'{Current.Text}' is not supported inside an objective body yet (plan/trigger/deadline are not implemented)", Current.Span);
                Advance();
            }
        }
        Expect(SyntaxKind.CloseBrace, "to close the objective body");
        return new ObjectiveDecl(name, kind, workItems, outcome, SpanTo(start));

        ObjectiveKind UnknownKind(string text)
        {
            _diagnostics.ReportError("AOL2013", $"Unknown objective kind '{text}'", Current.Span);
            return ObjectiveKind.Achievement;
        }
    }

    private WorkDecl ParseWorkDecl()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.WorkKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as work item name").Text;
        Expect(SyntaxKind.Equals, "after work item name");
        string capability = Expect(SyntaxKind.Identifier, "as the capability invoked by this work item").Text;
        Expect(SyntaxKind.OpenParen, "to start the work item's argument list");
        var args = new List<Expr>();
        if (!Is(SyntaxKind.CloseParen))
        {
            args.Add(ParseExpression());
            while (Is(SyntaxKind.Comma)) { Advance(); args.Add(ParseExpression()); }
        }
        Expect(SyntaxKind.CloseParen, "to close the work item's argument list");
        Expect(SyntaxKind.ByKeyword, "after a work item's call (expected 'by <assignee>')");
        string assignee = Expect(SyntaxKind.Identifier, "as the work item's assignee").Text;

        var after = new List<WorkDependency>();
        Expr? accept = null;
        while (Is(SyntaxKind.AfterKeyword) || Is(SyntaxKind.AcceptKeyword))
        {
            if (Is(SyntaxKind.AfterKeyword))
            {
                Advance();
                string afterName = Expect(SyntaxKind.Identifier, "after 'after'").Text;
                bool isSoft = Is(SyntaxKind.SoftKeyword);
                if (isSoft) Advance();
                after.Add(new WorkDependency(afterName, isSoft));
            }
            else
            {
                Advance();
                accept = ParseExpression();
            }
        }

        return new WorkDecl(name, capability, args, assignee, after, accept, SpanTo(start));
    }

    // ----- test (spec tests) -----

    private TestDecl ParseTestDecl()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.TestKeyword, "");
        string description = Expect(SyntaxKind.StringLiteral, "as the test's description").Value as string ?? "";
        Expect(SyntaxKind.OpenBrace, "to start the test body");

        var givens = new List<GivenStmt>();
        var expects = new List<ExpectStmt>();
        while (!Is(SyntaxKind.CloseBrace) && !Is(SyntaxKind.EndOfFile))
        {
            if (Is(SyntaxKind.GivenKeyword))
                givens.Add(ParseGiven());
            else if (Is(SyntaxKind.ExpectKeyword))
            {
                int eStart = Current.Span.Start;
                Advance();
                expects.Add(new ExpectStmt(ParseExpression(), SpanTo(eStart)));
            }
            else
            {
                _diagnostics.ReportError("AOL2022", $"'{Current.Text}' is not supported in a test body (expected 'given' or 'expect')", Current.Span);
                Advance();
            }
        }
        Expect(SyntaxKind.CloseBrace, "to close the test body");
        return new TestDecl(description, givens, expects, SpanTo(start));
    }

    private GivenStmt ParseGiven()
    {
        int start = Current.Span.Start;
        Expect(SyntaxKind.GivenKeyword, "");
        string name = Expect(SyntaxKind.Identifier, "as the given's name").Text;
        TypeRef? type = null;
        if (Is(SyntaxKind.Colon)) { Advance(); type = ParseTypeRef(); }
        Expect(SyntaxKind.Equals, "after a given's name (and optional type)");
        var value = ParseExpression();
        return new GivenStmt(name, type, value, SpanTo(start));
    }

    // ----- expressions (AOL §6, CEL-shaped) -----

    public Expr ParseExpression() => ParseTernary();

    private Expr ParseTernary()
    {
        int start = Current.Span.Start;
        var condition = ParseCoalesce();
        if (!Is(SyntaxKind.Question)) return condition;
        Advance();
        var whenTrue = ParseExpression();
        Expect(SyntaxKind.Colon, "in a ternary expression");
        var whenFalse = ParseExpression();
        return new TernaryExpr(condition, whenTrue, whenFalse, SpanTo(start));
    }

    private Expr ParseCoalesce()
    {
        int start = Current.Span.Start;
        var left = ParseOr();
        while (Is(SyntaxKind.QuestionQuestion))
        {
            Advance();
            left = new CoalesceExpr(left, ParseOr(), SpanTo(start));
        }
        return left;
    }

    private Expr ParseOr()
    {
        int start = Current.Span.Start;
        var left = ParseAnd();
        while (Is(SyntaxKind.PipePipe) || Is(SyntaxKind.OrKeyword))
        {
            Advance();
            left = new BinaryExpr(BinaryOperator.Or, left, ParseAnd(), SpanTo(start));
        }
        return left;
    }

    private Expr ParseAnd()
    {
        int start = Current.Span.Start;
        var left = ParseEquality();
        while (Is(SyntaxKind.AmpAmp) || Is(SyntaxKind.AndKeyword))
        {
            Advance();
            left = new BinaryExpr(BinaryOperator.And, left, ParseEquality(), SpanTo(start));
        }
        return left;
    }

    private Expr ParseEquality()
    {
        int start = Current.Span.Start;
        var left = ParseRelational();
        while (Is(SyntaxKind.EqualsEquals) || Is(SyntaxKind.BangEquals))
        {
            var op = TokenToBinaryOperator(Advance().Kind);
            left = new BinaryExpr(op, left, ParseRelational(), SpanTo(start));
        }
        return left;
    }

    private Expr ParseRelational()
    {
        int start = Current.Span.Start;
        var left = ParseAdditive();
        while (true)
        {
            if (Current.Kind is SyntaxKind.Less or SyntaxKind.LessEquals or SyntaxKind.Greater or SyntaxKind.GreaterEquals)
            {
                var op = TokenToBinaryOperator(Advance().Kind);
                left = new BinaryExpr(op, left, ParseAdditive(), SpanTo(start));
            }
            else if (Is(SyntaxKind.InKeyword))
            {
                Advance();
                left = new BinaryExpr(BinaryOperator.In, left, ParseRangeOperand(), SpanTo(start));
            }
            else break;
        }
        return left;
    }

    private Expr ParseRangeOperand()
    {
        int start = Current.Span.Start;
        var low = ParseAdditive();
        if (!Is(SyntaxKind.DotDot)) return low;
        Advance();
        var high = ParseAdditive();
        return new RangeExpr(low, high, SpanTo(start));
    }

    private Expr ParseAdditive()
    {
        int start = Current.Span.Start;
        var left = ParseMultiplicative();
        while (Is(SyntaxKind.Plus) || Is(SyntaxKind.Minus))
        {
            var op = TokenToBinaryOperator(Advance().Kind);
            left = new BinaryExpr(op, left, ParseMultiplicative(), SpanTo(start));
        }
        return left;
    }

    private Expr ParseMultiplicative()
    {
        int start = Current.Span.Start;
        var left = ParseUnary();
        while (Is(SyntaxKind.Star) || Is(SyntaxKind.Slash) || Is(SyntaxKind.Percent))
        {
            var op = TokenToBinaryOperator(Advance().Kind);
            left = new BinaryExpr(op, left, ParseUnary(), SpanTo(start));
        }
        return left;
    }

    private Expr ParseUnary()
    {
        int start = Current.Span.Start;
        if (Is(SyntaxKind.Bang) || Is(SyntaxKind.NotKeyword))
        {
            Advance();
            return new UnaryExpr(UnaryOperator.Not, ParseUnary(), SpanTo(start));
        }
        if (Is(SyntaxKind.Minus))
        {
            Advance();
            return new UnaryExpr(UnaryOperator.Negate, ParseUnary(), SpanTo(start));
        }
        return ParsePostfix();
    }

    private Expr ParsePostfix()
    {
        int start = Current.Span.Start;
        var expr = ParsePrimary();
        while (true)
        {
            if (Is(SyntaxKind.Dot) || Is(SyntaxKind.QuestionDot))
            {
                bool optional = Is(SyntaxKind.QuestionDot);
                Advance();
                string member = ExpectMemberName();
                if (Is(SyntaxKind.OpenParen))
                {
                    var callSpan = SpanTo(start);
                    Advance();
                    var args = ParseArgumentList();
                    Expect(SyntaxKind.CloseParen, "to close a call's argument list");
                    expr = new CallExpr(new MemberAccessExpr(expr, member, optional, callSpan), args, SpanTo(start));
                }
                else
                {
                    expr = new MemberAccessExpr(expr, member, optional, SpanTo(start));
                }
            }
            else if (Is(SyntaxKind.OpenBracket))
            {
                Advance();
                var index = ParseExpression();
                Expect(SyntaxKind.CloseBracket, "to close an index expression");
                expr = new IndexExpr(expr, index, SpanTo(start));
            }
            else if (Is(SyntaxKind.OpenParen) && expr is IdentifierExpr)
            {
                Advance();
                var args = ParseArgumentList();
                Expect(SyntaxKind.CloseParen, "to close a call's argument list");
                expr = new CallExpr(expr, args, SpanTo(start));
            }
            else break;
        }
        return expr;
    }

    /// <summary>Accepts an identifier or any reserved word as a member name after '.' — AOL's own
    /// reserved words are legitimate field/member names in other positions (e.g. <c>gather.output</c>).</summary>
    private string ExpectMemberName()
    {
        if (Is(SyntaxKind.Identifier) || Lexer.KeywordKinds.Contains(Current.Kind))
            return Advance().Text;
        _diagnostics.ReportError("AOL2015", $"Expected a member name after '.', found {Current.Kind} '{Current.Text}'", Current.Span);
        return Current.Text;
    }

    private MatchExpr ParseMatchExpr(int start)
    {
        Expect(SyntaxKind.MatchKeyword, "");
        var subject = ParseExpression();
        Expect(SyntaxKind.OpenBrace, "to start a match's arms");
        var arms = new List<MatchArm>();
        if (!Is(SyntaxKind.CloseBrace))
        {
            arms.Add(ParseMatchArm());
            while (Is(SyntaxKind.Comma)) { Advance(); arms.Add(ParseMatchArm()); }
        }
        Expect(SyntaxKind.CloseBrace, "to close a match's arms");
        return new MatchExpr(subject, arms, SpanTo(start));
    }

    private MatchArm ParseMatchArm()
    {
        string caseName = Expect(SyntaxKind.Identifier, "as a match arm's case name").Text;
        var bindings = new List<string>();
        if (Is(SyntaxKind.OpenParen))
        {
            Advance();
            if (!Is(SyntaxKind.CloseParen))
            {
                bindings.Add(Expect(SyntaxKind.Identifier, "as a binding name").Text);
                while (Is(SyntaxKind.Comma)) { Advance(); bindings.Add(Expect(SyntaxKind.Identifier, "as a binding name").Text); }
            }
            Expect(SyntaxKind.CloseParen, "to close a match arm's bindings");
        }
        Expect(SyntaxKind.Arrow, "after a match arm's case (expected '->')");
        var body = ParseExpression();
        return new MatchArm(caseName, bindings, body);
    }

    private List<Expr> ParseArgumentList()
    {
        var args = new List<Expr>();
        if (Is(SyntaxKind.CloseParen)) return args;
        args.Add(ParseExpression());
        while (Is(SyntaxKind.Comma)) { Advance(); args.Add(ParseExpression()); }
        return args;
    }

    private Expr ParsePrimary()
    {
        int start = Current.Span.Start;

        switch (Current.Kind)
        {
            case SyntaxKind.OpenParen:
            {
                Advance();
                var inner = ParseExpression();
                Expect(SyntaxKind.CloseParen, "to close a parenthesized expression");
                return inner;
            }
            case SyntaxKind.MatchKeyword:
                return ParseMatchExpr(start);
            case SyntaxKind.OpenBracket:
            {
                Advance();
                var elements = new List<Expr>();
                if (!Is(SyntaxKind.CloseBracket))
                {
                    elements.Add(ParseExpression());
                    while (Is(SyntaxKind.Comma)) { Advance(); elements.Add(ParseExpression()); }
                }
                Expect(SyntaxKind.CloseBracket, "to close a list literal");
                return new ListExpr(elements, SpanTo(start));
            }
            case SyntaxKind.OpenBrace:
            {
                Advance();
                var entries = new List<MapEntry>();
                if (!Is(SyntaxKind.CloseBrace))
                {
                    entries.Add(ParseMapEntry());
                    while (Is(SyntaxKind.Comma)) { Advance(); entries.Add(ParseMapEntry()); }
                }
                Expect(SyntaxKind.CloseBrace, "to close a map literal");
                return new MapExpr(entries, SpanTo(start));
            }
            case SyntaxKind.IntLiteral:
            {
                long value = (long)Advance().Value!;
                return TryFoldQuantity(value, start) ?? new IntLiteralExpr(value, SpanTo(start));
            }
            case SyntaxKind.DecimalLiteral:
            {
                decimal value = (decimal)Advance().Value!;
                return TryFoldQuantity(value, start) ?? new DecimalLiteralExpr(value, SpanTo(start));
            }
            case SyntaxKind.StringLiteral:
            case SyntaxKind.TripleQuotedString:
                return new StringLiteralExpr((string)Advance().Value!, SpanTo(start));
            case SyntaxKind.TrueKeyword:
                Advance();
                return new BoolLiteralExpr(true, SpanTo(start));
            case SyntaxKind.FalseKeyword:
                Advance();
                return new BoolLiteralExpr(false, SpanTo(start));
            case SyntaxKind.NullKeyword:
                Advance();
                return new NullLiteralExpr(SpanTo(start));
            case SyntaxKind.Identifier:
                return new IdentifierExpr(Advance().Text, SpanTo(start));
            default:
                // A reserved word is a legitimate plain identifier reference here too (not just
                // after '.', see ExpectMemberName): by the time an expression is expected, the
                // caller has already consumed whatever boundary keyword would otherwise end the
                // enclosing construct, so a keyword reaching here can only be someone's variable
                // name (e.g. 'output.citations' in an autonomy 'where' clause).
                if (Lexer.KeywordKinds.Contains(Current.Kind))
                    return new IdentifierExpr(Advance().Text, SpanTo(start));
                _diagnostics.ReportError("AOL2014", $"Expected an expression, found {Current.Kind} '{Current.Text}'", Current.Span);
                Advance();
                return new NullLiteralExpr(SpanTo(start));
        }
    }

    /// <summary>Folds <c>number %</c> (zero-width) or <c>number UNIT</c> (same line) into a <see cref="QuantityLiteralExpr"/>.</summary>
    private Expr? TryFoldQuantity(decimal number, int start)
    {
        var prevEnd = _tokens[_pos - 1].Span.End;
        if (Is(SyntaxKind.Percent) && Current.Span.Start == prevEnd)
        {
            Advance();
            return new QuantityLiteralExpr(number, "%", SpanTo(start));
        }
        if (Is(SyntaxKind.Identifier) && Current.Span.Line == _tokens[_pos - 1].Span.Line && UnitWords.Contains(Current.Text))
        {
            string unit = Advance().Text;
            return new QuantityLiteralExpr(number, unit, SpanTo(start));
        }
        return null;
    }

    private MapEntry ParseMapEntry()
    {
        var key = ParseExpression();
        Expect(SyntaxKind.Colon, "between a map key and its value");
        var value = ParseExpression();
        return new MapEntry(key, value);
    }

    private static BinaryOperator TokenToBinaryOperator(SyntaxKind kind) => kind switch
    {
        SyntaxKind.Plus => BinaryOperator.Add,
        SyntaxKind.Minus => BinaryOperator.Subtract,
        SyntaxKind.Star => BinaryOperator.Multiply,
        SyntaxKind.Slash => BinaryOperator.Divide,
        SyntaxKind.Percent => BinaryOperator.Modulo,
        SyntaxKind.EqualsEquals => BinaryOperator.Equal,
        SyntaxKind.BangEquals => BinaryOperator.NotEqual,
        SyntaxKind.Less => BinaryOperator.Less,
        SyntaxKind.LessEquals => BinaryOperator.LessOrEqual,
        SyntaxKind.Greater => BinaryOperator.Greater,
        SyntaxKind.GreaterEquals => BinaryOperator.GreaterOrEqual,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "not a binary operator token"),
    };

    private TextSpan SpanTo(int start)
    {
        var endToken = _tokens[Math.Max(0, _pos - 1)];
        int end = Math.Max(endToken.Span.End, start);
        return new TextSpan(start, end - start, endToken.Span.Line, 1);
    }
}

/// <summary>Placeholder node for a declaration kind the parser recognizes by name but does not yet build a real AST for.</summary>
public sealed record UnsupportedDecl(TextSpan Span) : Declaration(null, Span);
