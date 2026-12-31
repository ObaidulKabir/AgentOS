using System.Text;
using AgentOS.Language.Ast;

namespace AgentOS.Language.Formatting;

/// <summary>
/// Prints a parsed <see cref="ModuleFile"/> back to canonical AOL text (the basis of
/// <c>aos fmt</c> and ADR-0011's text round-trip guarantee). Known losses, none of which affect
/// whether the output re-parses or what it means to the checker/CSM:
/// comments and doc comments are not retained by the parser yet (ADR-0011 trivia is future
/// work); triple-quoted strings print as ordinary quoted strings; the <c>soft</c> modifier on
/// <c>after</c> dependencies is not recorded in the AST so it is not printed; and a
/// capability's <c>effects</c> clause is always printed, even if the source omitted it
/// (omitted and <c>effects none</c> mean the same thing).
/// </summary>
public static class ModulePrinter
{
    public static string Print(ModuleFile module)
    {
        var sb = new StringBuilder();
        sb.Append("module ").AppendLine(module.ModuleName);

        if (module.Imports.Count > 0)
        {
            sb.AppendLine();
            foreach (var import in module.Imports)
                sb.AppendLine(import.Alias is null ? $"import {import.QualifiedName}" : $"import {import.QualifiedName} as {import.Alias}");
        }

        foreach (var decl in module.Declarations)
        {
            sb.AppendLine();
            sb.Append(PrintDeclaration(decl));
        }
        // AppendLine uses the platform newline; canonical output is always LF (identical bytes on every OS).
        return sb.ToString().Replace("\r\n", "\n");
    }

    private static string PrintDeclaration(Declaration decl) => decl switch
    {
        TypeDecl t => PrintType(t),
        ArtifactDecl a => PrintArtifact(a),
        EnumDecl e => $"{Vis(e.IsPublic)}enum {e.Name} {{ {string.Join(", ", e.Members)} }}\n",
        UnionDecl u => PrintUnion(u),
        CapabilityDecl c => PrintCapability(c),
        AgentDecl a => PrintAgent(a),
        ContractDecl c => PrintContract(c),
        EvaluatorDecl e => PrintEvaluator(e),
        TraitDecl t => PrintTrait(t),
        TestDecl t => PrintTest(t),
        WorkspaceDecl w => PrintWorkspace(w),
        CommandDecl c => PrintCommandDecl(c),
        ApplicationDecl a => PrintApplication(a),
        _ => throw new NotSupportedException($"Cannot print declaration {decl.GetType().Name}"),
    };

    private static string Vis(bool isPublic) => isPublic ? "public " : "";

    internal static string PrintTypeRef(TypeRef t)
    {
        var sb = new StringBuilder(t.Name);
        if (t.TypeArguments.Count > 0)
            sb.Append('<').Append(string.Join(", ", t.TypeArguments.Select(PrintTypeRef))).Append('>');
        if (t.IsOptional) sb.Append('?');
        if (t.Refinement is not null) sb.Append(" where ").Append(ExprPrinter.Print(t.Refinement));
        return sb.ToString();
    }

    private static string PrintField(FieldDecl f) =>
        $"  {f.Name}: {PrintTypeRef(f.Type)}" + (f.DefaultValue is null ? "" : $" = {ExprPrinter.Print(f.DefaultValue)}");

    private static string PrintType(TypeDecl t)
    {
        if (t.AliasOf is not null)
            return $"{Vis(t.IsPublic)}type {t.Name} = {PrintTypeRef(t.AliasOf)}\n";
        return $"{Vis(t.IsPublic)}type {t.Name} {{\n{string.Join("", t.Fields.Select(f => PrintField(f) + "\n"))}}}\n";
    }

    private static string PrintArtifact(ArtifactDecl a) =>
        $"{Vis(a.IsPublic)}artifact {a.Name} {{\n{string.Join("", a.Fields.Select(f => PrintField(f) + "\n"))}}}\n";

    private static string PrintUnion(UnionDecl u)
    {
        string PrintCase(UnionCase c) => c.Fields.Count == 0
            ? c.Name
            : $"{c.Name}({string.Join(", ", c.Fields.Select(f => $"{f.Name}: {PrintTypeRef(f.Type)}"))})";
        return $"{Vis(u.IsPublic)}union {u.Name} {{ {string.Join(", ", u.Cases.Select(PrintCase))} }}\n";
    }

    private static string PrintEffect(EffectClass e) => e switch
    {
        EffectClass.None => "none",
        EffectClass.ReadInternal => "read.internal",
        EffectClass.ReadExternal => "read.external",
        EffectClass.WriteInternal => "write.internal",
        EffectClass.WriteExternal => "write.external",
        _ => throw new ArgumentOutOfRangeException(nameof(e), e, null),
    };

    private static string PrintCapability(CapabilityDecl c)
    {
        var parameters = string.Join(", ", c.Parameters.Select(p =>
            $"{p.Name}: {PrintTypeRef(p.Type)}" + (p.DefaultValue is null ? "" : $" = {ExprPrinter.Print(p.DefaultValue)}")));
        return $"{Vis(c.IsPublic)}capability {c.Name}({parameters}) -> {PrintTypeRef(c.ReturnType)} {{\n  effects {PrintEffect(c.Effects)}\n}}\n";
    }

    private static string PrintTest(TestDecl t)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"test {ExprPrinter.Quote(t.Description)} {{");
        foreach (var g in t.Givens)
            sb.AppendLine($"  given {g.Name}" + (g.Type is null ? "" : $": {PrintTypeRef(g.Type)}") + $" = {ExprPrinter.Print(g.Value)}");
        foreach (var e in t.Expects)
            sb.AppendLine($"  expect {ExprPrinter.Print(e.Condition)}");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string PrintTrait(TraitDecl t)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"trait {t.Name} {{");
        if (t.Model is not null)
        {
            sb.AppendLine("  model {");
            foreach (var r in t.Model.Requirements) sb.AppendLine("    " + PrintModelRequirement(r));
            sb.AppendLine("  }");
        }
        if (t.Autonomy.Count > 0)
        {
            sb.AppendLine("  autonomy {");
            PrintRules(sb, t.Autonomy, "    ");
            sb.AppendLine("  }");
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string PrintEvaluator(EvaluatorDecl e)
    {
        var parameters = string.Join(", ", e.Parameters.Select(p =>
            $"{p.Name}: {PrintTypeRef(p.Type)}" + (p.DefaultValue is null ? "" : $" = {ExprPrinter.Print(p.DefaultValue)}")));
        var sb = new StringBuilder();
        sb.AppendLine($"{Vis(e.IsPublic)}evaluator {e.Name}({parameters}) -> {PrintTypeRef(e.ReturnType)}");
        if (e.Kind == EvaluatorKind.Extension)
        {
            sb.AppendLine($"  implemented by {e.Host} {ExprPrinter.Quote(e.Implementation ?? "")}");
            sb.AppendLine($"  effects {PrintEffect(e.Effects)}");
        }
        else
        {
            sb.AppendLine("  judged by model {");
            if (e.Rubric is not null) sb.AppendLine($"    rubric = {ExprPrinter.Print(e.Rubric)}");
            if (e.Model is not null)
            {
                sb.AppendLine("    model {");
                foreach (var r in e.Model.Requirements) sb.AppendLine("      " + PrintModelRequirement(r));
                sb.AppendLine("    }");
            }
            sb.AppendLine("  }");
        }
        return sb.ToString();
    }

    private static string PrintContract(ContractDecl c)
    {
        var sb = new StringBuilder();
        sb.Append(Vis(c.IsPublic)).Append("contract ").Append(c.Name);
        if (c.Parameters.Count > 0)
            sb.Append('(').Append(string.Join(", ", c.Parameters.Select(p =>
                $"{p.Name}: {PrintTypeRef(p.Type)}" + (p.DefaultValue is null ? "" : $" = {ExprPrinter.Print(p.DefaultValue)}")))).Append(')');
        sb.Append(" for ").Append(PrintTypeRef(c.SubjectType)).AppendLine(" {");

        foreach (var crit in c.Criteria)
        {
            sb.Append("  ").Append(crit.IsMandatory ? "require " : "advise ").Append(ExprPrinter.Print(crit.Check));
            if (crit.Independence is not null) sb.Append(" independent ").Append(crit.Independence);
            sb.AppendLine();
        }

        if (c.Remediation.Count > 0)
        {
            sb.AppendLine("  remediate {");
            foreach (var step in c.Remediation)
            {
                sb.Append("    ").Append(step.Kind);
                if (step.Role is not null) sb.Append(" from ").Append(step.Role);
                if (step.MaxAttempts is { } max) sb.Append(" max ").Append(max);
                sb.AppendLine();
            }
            sb.AppendLine("  }");
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string PrintAgent(AgentDecl a)
    {
        var sb = new StringBuilder();
        sb.Append(Vis(a.IsPublic)).Append("agent ").Append(a.Name);
        if (a.ExtendsAgent is not null) sb.Append(" extends ").Append(a.ExtendsAgent);
        if (a.Traits.Count > 0) sb.Append(" with ").Append(string.Join(", ", a.Traits));
        sb.AppendLine(" {");

        if (a.Role is not null) sb.AppendLine($"  role {ExprPrinter.Print(a.Role)}");
        if (a.Provides.Count > 0) sb.AppendLine($"  provides {string.Join(", ", a.Provides)}");
        if (a.Uses.Count > 0) sb.AppendLine($"  uses {string.Join(", ", a.Uses)}");

        if (a.Model is not null)
        {
            sb.AppendLine("  model {");
            foreach (var r in a.Model.Requirements)
                sb.AppendLine("    " + PrintModelRequirement(r));
            sb.AppendLine("  }");
        }

        if (a.Autonomy.Count > 0)
        {
            sb.AppendLine("  autonomy {");
            PrintRules(sb, a.Autonomy, "    ");
            sb.AppendLine("  }");
        }

        foreach (var profile in a.Profiles)
        {
            sb.AppendLine($"  profile {profile.Name} {{");
            if (profile.Model is not null)
            {
                sb.AppendLine("    model {");
                foreach (var r in profile.Model.Requirements) sb.AppendLine("      " + PrintModelRequirement(r));
                sb.AppendLine("    }");
            }
            if (profile.Autonomy.Count > 0)
            {
                sb.AppendLine("    autonomy {");
                PrintRules(sb, profile.Autonomy, "      ");
                sb.AppendLine("    }");
            }
            sb.AppendLine("  }");
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void PrintRules(StringBuilder sb, IReadOnlyList<AutonomyRule> rules, string indent)
    {
        foreach (var rule in rules)
        {
            string verdict = rule.Verdict switch
            {
                AutonomyVerdict.Allow => "allow",
                AutonomyVerdict.Deny => "deny",
                _ => "require approval",
            };
            sb.Append(indent).Append(verdict).Append(' ').Append(rule.Action);
            if (rule.Where is not null) sb.Append(" where ").Append(ExprPrinter.Print(rule.Where));
            sb.AppendLine();
        }
    }

    private static string PrintCommand(CommandStmt c) => c.Kind switch
    {
        "switch" => $"switch {c.Args[0]} to profile {c.Args[1]}",
        "assign" => $"assign {c.Args[0]} to {c.Args[1]}",
        "request revision" => $"request revision of {c.Args[0]}",
        _ => c.Args.Count == 0 ? c.Kind : $"{c.Kind} {c.Args[0]}",
    };

    /// <summary>The parser stores <c>require contextWindow &gt;= 128k tokens</c> with a value of <c>contextWindow &gt;= 128k tokens</c> — the subject repeated as the left operand — so print only the operator and right-hand side after the name.</summary>
    private static string PrintModelRequirement(ModelRequirement r)
    {
        string kind = r.Kind == ModelRequirementKind.Require ? "require" : "prefer";
        string head = $"{kind} {r.Name}";
        return r.Value switch
        {
            null => head,
            BinaryExpr b when b.Left is IdentifierExpr id && id.Name == r.Name =>
                $"{head} {ExprPrinter.OperatorText(b.Operator)} {ExprPrinter.Print(b.Right)}",
            IdentifierExpr id when id.Name == r.Name => head,
            var other => $"{head} {ExprPrinter.Print(other)}",
        };
    }

    private static string PrintApplication(ApplicationDecl app)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"application {app.Name} {{");

        foreach (var i in app.Inputs)
            sb.AppendLine($"  input {i.Name}: {PrintTypeRef(i.Type)}" + (i.DefaultValue is null ? "" : $" = {ExprPrinter.Print(i.DefaultValue)}"));
        foreach (var o in app.Outputs)
            sb.AppendLine($"  output {o.Name}: {PrintTypeRef(o.Type)} = {ExprPrinter.Print(o.ValueRef)}");
        foreach (var c in app.Configs)
            sb.AppendLine($"  config {c.Name}: {PrintTypeRef(c.Type)}" + (c.DefaultValue is null ? "" : $" = {ExprPrinter.Print(c.DefaultValue)}"));
        foreach (var r in app.Requires)
            sb.AppendLine(r.Kind == RequiresKind.Role
                ? $"  requires role {r.Name}"
                : $"  requires source {r.Name}: {PrintTypeRef(r.Type!)}");

        if (app.Budget is not null)
        {
            sb.AppendLine("  budget {");
            foreach (var l in app.Budget.Limits)
                sb.AppendLine($"    {l.Dimension} {(l.IsUpperBound ? "<=" : ">=")} {ExprPrinter.Print(l.Limit)}");
            if (app.Budget.WarnAt is not null)
                sb.AppendLine($"    warn at {ExprPrinter.Print(app.Budget.WarnAt)}");
            sb.AppendLine("  }");
        }

        if (app.AttemptsLimit is { } attemptsLimit)
            sb.AppendLine($"  attempts max {attemptsLimit.MaxAttempts}");

        foreach (var s in app.Spaces)
        {
            sb.AppendLine($"  space {s.Name} {s.Pattern} {{");
            if (s.Members.Count > 0) sb.AppendLine($"    members {string.Join(", ", s.Members)}");
            sb.AppendLine("  }");
        }

        foreach (var o in app.Objectives)
        {
            sb.AppendLine($"  objective {o.Name} {o.Kind.ToString().ToLowerInvariant()} {{");
            foreach (var w in o.WorkItems)
            {
                sb.Append($"    work {w.Name} = {w.CapabilityName}({string.Join(", ", w.Arguments.Select(ExprPrinter.Print))}) by {w.Assignee}");
                foreach (var after in w.AfterDependencies) sb.Append(after.IsSoft ? $" after {after.Name} soft" : $" after {after.Name}");
                if (w.AcceptContract is not null) sb.Append($" accept {ExprPrinter.Print(w.AcceptContract)}");
                sb.AppendLine();
            }
            if (o.Outcome is { } outcome)
            {
                sb.Append($"    outcome {outcome.Name} = {ExprPrinter.Print(outcome.Value)}");
                if (outcome.AcceptContract is not null) sb.Append($" accept {ExprPrinter.Print(outcome.AcceptContract)}");
                sb.AppendLine();
            }
            sb.AppendLine("  }");
        }

        foreach (var r in app.Reactions)
        {
            sb.AppendLine($"  on {r.EventType}" + (r.Where is null ? "" : $" where {ExprPrinter.Print(r.Where)}") + " {");
            foreach (var cmd in r.Commands) sb.AppendLine("    " + PrintCommand(cmd));
            sb.AppendLine("  }");
        }

        foreach (var p in app.Policies)
        {
            sb.AppendLine($"  policy {p.Name} {{");
            if (p.AttemptsLimit is { } policyAttempts)
                sb.AppendLine($"    attempts max {policyAttempts.MaxAttempts}");
            PrintRules(sb, p.Rules, "    ");
            sb.AppendLine("  }");
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string PrintWorkspace(WorkspaceDecl w)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{Vis(w.IsPublic)}workspace {w.Name} {{");
        if (w.Source is { } src)
        {
            if (src.Kind == WorkspaceSourceKind.Git)
                sb.AppendLine($"  source git {ExprPrinter.Quote(src.Location)}" + (src.Commit is null ? "" : $" at commit {ExprPrinter.Quote(src.Commit)}"));
            else
                sb.AppendLine($"  source folder {ExprPrinter.Quote(src.Location)}");
        }
        if (w.Image is not null) sb.AppendLine($"  image {ExprPrinter.Quote(w.Image)}");
        if (w.Limits is { } lim)
        {
            var parts = new List<string>();
            if (lim.Memory is not null) parts.Add($"memory {ExprPrinter.Print(lim.Memory)}");
            if (lim.Disk is not null) parts.Add($"disk {ExprPrinter.Print(lim.Disk)}");
            if (lim.Files is not null) parts.Add($"files {ExprPrinter.Print(lim.Files)}");
            if (parts.Count > 0) sb.AppendLine($"  limits {{ {string.Join(", ", parts)} }}");
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string PrintCommandDecl(CommandDecl c)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{Vis(c.IsPublic)}command {c.Name} in {c.WorkspaceName} {{");
        if (c.Run is not null) sb.AppendLine($"  run {ExprPrinter.Print(c.Run)}");
        foreach (var p in c.Parameters)
        {
            sb.Append($"  parameter {p.Name}");
            if (p.Type is not null) sb.Append($": {PrintTypeRef(p.Type)}");
            if (p.Pattern is not null) sb.Append($" matching {ExprPrinter.Quote(p.Pattern)}");
            sb.AppendLine();
        }
        if (c.Hosts is not null) sb.AppendLine($"  hosts {ExprPrinter.Print(c.Hosts)}");
        if (c.Timeout is not null) sb.AppendLine($"  timeout {ExprPrinter.Print(c.Timeout)}");
        if (c.Limits is { } lim)
        {
            var parts = new List<string>();
            if (lim.Cpu is not null) parts.Add($"cpu {ExprPrinter.Print(lim.Cpu)}");
            if (lim.Memory is not null) parts.Add($"memory {ExprPrinter.Print(lim.Memory)}");
            if (lim.Output is not null) parts.Add($"output {ExprPrinter.Print(lim.Output)}");
            if (lim.Timeout is not null) parts.Add($"timeout {ExprPrinter.Print(lim.Timeout)}");
            if (parts.Count > 0) sb.AppendLine($"  limits {{ {string.Join(", ", parts)} }}");
        }
        sb.AppendLine("}");
        return sb.ToString();
    }
}
