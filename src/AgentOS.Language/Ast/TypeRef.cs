using AgentOS.Language.Syntax;

namespace AgentOS.Language.Ast;

/// <summary>A type reference as written in source: a name, optional generic arguments, optional refinement (AOL §5).</summary>
public sealed record TypeRef(string Name, IReadOnlyList<TypeRef> TypeArguments, bool IsOptional, Expr? Refinement, TextSpan Span);
