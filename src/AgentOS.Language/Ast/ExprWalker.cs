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
            // Literals (Int/Decimal/String/Bool/Null/Quantity) reference nothing further.
        }
    }
}
