namespace AgentOS.Language.Syntax;

/// <summary>Token kinds for AOL source, including CEL-shaped expression tokens (AOL §6, ADR-0035).</summary>
public enum SyntaxKind
{
    // Trivia / control
    EndOfFile,
    BadToken,

    // Literals
    IntLiteral,
    DecimalLiteral,
    QuantityLiteral,   // e.g. 2 USD, 30 min, 128k tokens, 80% — number + unit, lexed as one token
    StringLiteral,
    TripleQuotedString,
    Identifier,

    // Keywords (declaration kinds, AOL §4.1 / Appendix B)
    PackageKeyword, VersionKeyword, EditionKeyword, DependsKeyword, ExtensionsKeyword,
    ModuleKeyword, ImportKeyword, AsKeyword, PublicKeyword,
    TypeKeyword, EnumKeyword, UnionKeyword, ArtifactKeyword,
    CapabilityKeyword, EffectsKeyword, QualityKeyword, CostKeyword, EstimateKeyword, PerKeyword,
    AgentKeyword, RoleKeyword, FromKeyword, ProvidesKeyword, UsesKeyword, ModelKeyword,
    RequireKeyword, PreferKeyword, PinKeyword, AutonomyKeyword, AllowKeyword, DenyKeyword,
    ContextKeyword, ProfileKeyword, ExecutionKeyword, ConcurrencyKeyword, BehaviorKeyword,
    TraitKeyword, ExtendsKeyword, WithKeyword,
    ObjectiveKeyword, WorkKeyword, ByKeyword, AfterKeyword, AcceptKeyword, SoftKeyword,
    CompetingKeyword, SelectKeyword, BestKeyword, OutcomeKeyword, PlanKeyword, TriggerKeyword,
    DeadlineKeyword, LimitKeyword, HoldsKeyword, CheckKeyword, RepairKeyword, EveryKeyword,
    SpaceKeyword, MembersKeyword, ProtocolKeyword, ShareKeyword, RetainKeyword, PromoteKeyword, WhenKeyword,
    ContractKeyword, ForKeyword, AdviseKeyword, IndependentKeyword, CalibratedKeyword, FallbackKeyword,
    InconclusiveKeyword, ConfidenceKeyword, AuditKeyword, RemediateKeyword, ReviseKeyword, MaxKeyword,
    EscalateKeyword, RequestKeyword, WaiverKeyword, FailKeyword,
    EvaluatorKeyword, ImplementedKeyword, JudgedKeyword, RubricKeyword,
    PolicyKeyword, RequiresKeyword, ApplicationKeyword, InputKeyword, OutputKeyword, ConfigKeyword,
    BudgetKeyword, WarnKeyword, AtKeyword, ApprovalKeyword,
    OnKeyword, WhereKeyword, ActivateKeyword, AssignKeyword, SwitchKeyword, ToKeyword, NotifyKeyword,
    SuspendKeyword, ResumeKeyword, CancelKeyword, ProposeKeyword, EmitKeyword, ReoptimizeKeyword,
    LetKeyword, MatchKeyword, TestKeyword, GivenKeyword, ExpectKeyword,
    OptimizeKeyword, ObjectiveFnLexicographicKeyword,

    // Boolean / option literals
    TrueKeyword, FalseKeyword, NullKeyword,

    // Punctuation
    OpenBrace, CloseBrace, OpenParen, CloseParen, OpenBracket, CloseBracket,
    Comma, Colon, Semicolon, Dot, DotDot, QuestionDot, QuestionQuestion, Arrow,
    Equals, EqualsEquals, BangEquals, Bang, Question,
    Plus, Minus, Star, Slash, Percent,
    Less, LessEquals, Greater, GreaterEquals,
    AmpAmp, PipePipe,
    At,

    // Contextual operator keywords
    InKeyword, NotKeyword, AndKeyword, OrKeyword,

    // Comments / docs (usually skipped, but doc comments are retained)
    LineComment, DocComment, BlockComment,
}
