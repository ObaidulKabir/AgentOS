using AgentOS.Language.Diagnostics;
using AgentOS.Language.Evaluation;
using AgentOS.Language.Syntax;

namespace AgentOS.Language.Csm;

/// <summary>
/// One achievement work item. <see cref="DependsOn"/> is the explicit <c>after</c> list plus
/// names inferred from arguments such as <c>gather.output</c>. <see cref="ArgumentSources"/>
/// are those arguments as written, so a later item can be given an earlier artifact.
/// <see cref="Parameters"/> are the capability's parameter names, in the order of the arguments, and
/// <see cref="TextInputs"/> the application inputs an argument may name to be given the run's input text.
/// </summary>
public sealed record DeclaredWorkItem(
    string ApplicationName,
    string WorkItemName,
    string Assignee,
    string Instruction,
    string ArtifactType,
    string CapabilityId,
    IReadOnlyList<string> DependsOn,
    IReadOnlyList<string> ArgumentSources,
    string? AcceptContract = null,
    IReadOnlyList<string>? AgentUses = null,
    IReadOnlyList<string>? Parameters = null,
    IReadOnlyList<string>? TextInputs = null);

public static class DeclaredWork
{
    public static DeclaredWorkItem? FirstAchievement(CompiledModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        return Items(module).FirstOrDefault();
    }

    /// <summary>
    /// Achievement work items of the first achievement objective, roots first.
    /// Returns null when the items contain a cycle the checker should already have rejected.
    /// </summary>
    public static IReadOnlyList<DeclaredWorkItem>? AchievementPlan(CompiledModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        var items = Items(module);
        if (items.Count == 0)
        {
            return items;
        }

        var ordered = Order(items);
        return ordered.Count == items.Count ? ordered : null;
    }

    /// <summary>
    /// The application inputs that stand for the one text a run is started with: those with no default, or the first
    /// <c>Text</c> input when every input has one. Any other input has only its default.
    /// </summary>
    public static IReadOnlyList<string> TextInputs(ApplicationVersionCsm application)
    {
        ArgumentNullException.ThrowIfNull(application);
        var given = application.Inputs.Where(input => input.DefaultValueSource is null).ToArray();
        return (given.Length > 0 ? given : application.Inputs.Where(input => input.Type.Name == "Text").Take(1)).Select(input => input.Name).ToArray();
    }

    private static List<DeclaredWorkItem> Items(CompiledModule module)
    {
        var application = module.Nodes.OfType<ApplicationVersionCsm>().FirstOrDefault();
        var objective = application?.Objectives.FirstOrDefault(o => o.Kind == "Achievement");
        if (application is null || objective is null)
        {
            return [];
        }

        var textInputs = TextInputs(application);
        return objective.WorkItems.Select(work =>
        {
            var agent = module.Nodes.OfType<AgentDefinitionCsm>().FirstOrDefault(a => a.Name == work.Assignee);
            var capability = module.Nodes.OfType<CapabilityCsm>()
                .FirstOrDefault(c => c.Id == work.CapabilityId || c.Name == work.CapabilityId);
            return new DeclaredWorkItem(
                application.Name,
                work.Name,
                work.Assignee,
                InstructionText(agent?.RoleInstructionSource),
                capability?.ReturnType.Name ?? "Text",
                work.CapabilityId,
                work.DependsOn,
                work.ArgumentSources,
                work.AcceptContractSource,
                agent?.Uses,
                capability?.Parameters.Select(parameter => parameter.Name).ToArray(),
                textInputs);
        }).ToList();
    }

    /// <summary>
    /// The CSM keeps the role as CEL source (<c>'Don\'t guess.'</c>); the model needs its value.
    /// A role that needs run-time bindings cannot be evaluated here and stays as source.
    /// </summary>
    private static string InstructionText(string? source)
    {
        if (string.IsNullOrEmpty(source))
        {
            return "";
        }

        var diagnostics = new DiagnosticBag();
        var expr = new Parser(new Lexer(source, diagnostics).Tokenize(), diagnostics).ParseExpression();
        if (diagnostics.HasErrors)
        {
            return source;
        }

        try
        {
            return Evaluator.Evaluate(expr, EvalContext.Empty) as string ?? source;
        }
        catch (EvaluationException)
        {
            return source;
        }
    }

    private static List<DeclaredWorkItem> Order(List<DeclaredWorkItem> items)
    {
        var byName = items.ToDictionary(i => i.WorkItemName);
        var remaining = items.ToDictionary(
            i => i.WorkItemName,
            i => i.DependsOn.Count(name => byName.ContainsKey(name)));
        var waiting = new Dictionary<string, List<string>>();
        foreach (var item in items)
        {
            foreach (var name in item.DependsOn)
            {
                if (!byName.ContainsKey(name))
                {
                    continue;
                }

                if (!waiting.TryGetValue(name, out var list))
                {
                    list = [];
                    waiting[name] = list;
                }

                list.Add(item.WorkItemName);
            }
        }

        var ready = new Queue<string>(items.Where(i => remaining[i.WorkItemName] == 0).Select(i => i.WorkItemName));
        var ordered = new List<DeclaredWorkItem>();
        while (ready.Count > 0)
        {
            var name = ready.Dequeue();
            ordered.Add(byName[name]);
            if (!waiting.TryGetValue(name, out var next))
            {
                continue;
            }

            foreach (var dependent in next)
            {
                remaining[dependent]--;
                if (remaining[dependent] == 0)
                {
                    ready.Enqueue(dependent);
                }
            }
        }

        return ordered;
    }
}
