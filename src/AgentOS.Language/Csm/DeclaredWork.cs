namespace AgentOS.Language.Csm;

/// <summary>
/// The first achievement work item in a compiled module. Later items, and any dependencies
/// between them, are left for the planner. This is the M1 walking-skeleton slice: one
/// declared work item.
/// </summary>
public sealed record DeclaredWorkItem(
    string ApplicationName,
    string WorkItemName,
    string Assignee,
    string Instruction,
    string ArtifactType,
    string CapabilityId);

public static class DeclaredWork
{
    public static DeclaredWorkItem? FirstAchievement(CompiledModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        var application = module.Nodes.OfType<ApplicationVersionCsm>().FirstOrDefault();
        if (application is null)
        {
            return null;
        }

        var objective = application.Objectives.FirstOrDefault(o => o.Kind == "Achievement");
        var work = objective?.WorkItems.FirstOrDefault();
        if (work is null)
        {
            return null;
        }

        var agent = module.Nodes.OfType<AgentDefinitionCsm>().FirstOrDefault(a => a.Name == work.Assignee);
        var capability = module.Nodes.OfType<CapabilityCsm>()
            .FirstOrDefault(c => c.Id == work.CapabilityId || c.Name == work.CapabilityId);

        return new DeclaredWorkItem(
            application.Name,
            work.Name,
            work.Assignee,
            agent?.RoleInstructionSource ?? "",
            capability?.ReturnType.Name ?? "Text",
            work.CapabilityId);
    }
}
