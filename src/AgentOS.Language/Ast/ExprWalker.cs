namespace AgentOS.Language.Ast;

/// <summary>
/// Shared expression traversal used by both <see cref="Semantics.Checker"/> (dependency-cycle
/// detection) and <see cref="Csm.Lowering"/> (dependency recording) so the one thing that must
/// agree between them — which identifiers an expression references, including through member
/// and index access — is defined exactly once (AOL §4.6's "referencing x.output" rule).
/// </summary>
public static class ExprWalker
{
    /// <summary>All bare identifier names referenced anywhere inside <paramref name="expr"/>, including as the root of a member/index chain or call target.</summary>
    public static IEnumerable<string> CollectIdentifierNames(Expr expr)
    {
        var found = new List<string>();
        Walk(expr, found);
        return found;
    }

    /// <summary>Plain function-style calls (<c>Name(args)</c>) anywhere in <paramref name="expr"/>; method-style calls such as <c>xs.all(...)</c> are not included.</summary>
    public static IEnumerable<(string Name, CallExpr Call)> CollectPlainCalls(Expr expr)
    {
        var found = new List<(string, CallExpr)>();
        void Visit(Expr e)
        {
            switch (e)
            {
                case CallExpr c:
                    if (c.Callee is IdentifierExpr id) found.Add((id.Name, c));
                    else Visit(c.Callee);
                    foreach (var a in c.Arguments) Visit(a);
                    break;
                case MemberAccessExpr m: Visit(m.Target); break;
                case IndexExpr ix: Visit(ix.Target); Visit(ix.Index); break;
                case BinaryExpr b: Visit(b.Left); Visit(b.Right); break;
                case UnaryExpr u: Visit(u.Operand); break;
                case TernaryExpr t: Visit(t.Condition); Visit(t.WhenTrue); Visit(t.WhenFalse); break;
                case CoalesceExpr co: Visit(co.Left); Visit(co.Right); break;
                case RangeExpr r: Visit(r.Low); Visit(r.High); break;
                case ListExpr l: foreach (var el in l.Elements) Visit(el); break;
                case MapExpr mp: foreach (var en in mp.Entries) { Visit(en.Key); Visit(en.Value); } break;
                case MatchExpr match: Visit(match.Subject); foreach (var arm in match.Arms) Visit(arm.Body); break;
            }
        }
        Visit(expr);
        return found;
    }

    /// <summary>Every <see cref="MatchExpr"/> reachable inside <paramref name="expr"/>, including nested ones (a match arm's own body may itself be a match).</summary>
    public static IEnumerable<MatchExpr> CollectMatchExpressions(Expr expr)
    {
        var found = new List<MatchExpr>();
        void Visit(Expr e)
        {
            if (e is MatchExpr match)
            {
                found.Add(match);
                Visit(match.Subject);
                foreach (var arm in match.Arms) Visit(arm.Body);
                return;
            }
            switch (e)
            {
                case MemberAccessExpr m: Visit(m.Target); break;
                case IndexExpr ix: Visit(ix.Target); Visit(ix.Index); break;
                case CallExpr c: Visit(c.Callee); foreach (var a in c.Arguments) Visit(a); break;
                case BinaryExpr b: Visit(b.Left); Visit(b.Right); break;
                case UnaryExpr u: Visit(u.Operand); break;
                case TernaryExpr t: Visit(t.Condition); Visit(t.WhenTrue); Visit(t.WhenFalse); break;
                case CoalesceExpr co: Visit(co.Left); Visit(co.Right); break;
                case RangeExpr r: Visit(r.Low); Visit(r.High); break;
                case ListExpr l: foreach (var el in l.Elements) Visit(el); break;
                case MapExpr mp: foreach (var en in mp.Entries) { Visit(en.Key); Visit(en.Value); } break;
            }
        }
        Visit(expr);
        return found;
    }

    private static void Walk(Expr e, List<string> found)
    {
        switch (e)
        {
            case IdentifierExpr id:
                found.Add(id.Name);
                break;
            case MemberAccessExpr m:
                Walk(m.Target, found);
                break;
            case IndexExpr ix:
                Walk(ix.Target, found); Walk(ix.Index, found);
                break;
            case CallExpr c:
                Walk(c.Callee, found);
                foreach (var a in c.Arguments) Walk(a, found);
                break;
            case BinaryExpr b:
                Walk(b.Left, found); Walk(b.Right, found);
                break;
            case UnaryExpr u:
                Walk(u.Operand, found);
                break;
            case TernaryExpr t:
                Walk(t.Condition, found); Walk(t.WhenTrue, found); Walk(t.WhenFalse, found);
                break;
            case CoalesceExpr co:
                Walk(co.Left, found); Walk(co.Right, found);
                break;
            case RangeExpr r:
                Walk(r.Low, found); Walk(r.High, found);
                break;
            case ListExpr l:
                foreach (var el in l.Elements) Walk(el, found);
                break;
            case MapExpr mp:
                foreach (var entry in mp.Entries) { Walk(entry.Key, found); Walk(entry.Value, found); }
                break;
            case MatchExpr match:
                Walk(match.Subject, found);
                // Arm bindings are introductions, not references, and are not excluded from the
                // body's own identifier names below — a binding that happens to share a name
                // with something else (e.g. a work item) is a theoretical, very unlikely false
                // positive this walker does not special-case.
                foreach (var arm in match.Arms) Walk(arm.Body, found);
                break;
            // Literals (Int/Decimal/String/Bool/Null/Quantity) reference nothing further.
        }
    }
}
