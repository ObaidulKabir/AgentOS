using System.Text.Json;
using AgentOS.Language.Csm;
using AgentOS.Resources;

namespace AgentOS.Runtime.Services;

/// <summary>What an application's agents and mandatory gates require of a model, read from the compiled module.</summary>
public sealed class ModelNeeds
{
    private readonly Dictionary<string, AgentDefinitionCsm> _agents;
    private readonly Dictionary<string, IReadOnlyList<GateNeed>> _gates;

    private ModelNeeds(Dictionary<string, AgentDefinitionCsm> agents, Dictionary<string, IReadOnlyList<GateNeed>> gates)
    {
        _agents = agents;
        _gates = gates;
    }

    public static ModelNeeds From(CompiledModule module, IReadOnlyList<DeclaredWorkItem> plan)
    {
        var agents = module.Nodes.OfType<AgentDefinitionCsm>().ToDictionary(agent => agent.Name, StringComparer.Ordinal);
        var contracts = module.Nodes.OfType<ContractCsm>().ToDictionary(contract => contract.Name, StringComparer.Ordinal);
        var evaluators = module.Nodes.OfType<EvaluatorCsm>().ToDictionary(evaluator => evaluator.Name, StringComparer.Ordinal);
        var gates = new Dictionary<string, IReadOnlyList<GateNeed>>(StringComparer.Ordinal);
        foreach (var item in plan.Where(item => item.AcceptContract is not null))
        {
            if (!contracts.TryGetValue(Callee(item.AcceptContract!), out var contract))
            {
                continue;
            }

            gates[item.WorkItemName] = contract.Criteria
                .Where(criterion => criterion.IsMandatory)
                .Select(criterion => (criterion, evaluator: evaluators.GetValueOrDefault(Callee(criterion.CheckSource))))
                // A deterministic evaluator needs no model and is independent of the producer by construction.
                .Where(pair => pair.evaluator is not null && (pair.evaluator.RubricSource is not null || pair.evaluator.ModelRequirements.Count > 0))
                .Select(pair => new GateNeed(pair.evaluator!.Name, pair.criterion.Independence, Needs(pair.evaluator.ModelRequirements)))
                .ToList();
        }

        return new ModelNeeds(agents, gates);
    }

    /// <summary>Chooses an offering for one work item by the requirements of its agent and its gates.</summary>
    public ModelAllocation Choose(OfferingCatalog catalog, string workItemName, string agentName, string? profileName) =>
        ModelSelector.Select(catalog, RequirementsOf(agentName, profileName), _gates.GetValueOrDefault(workItemName) ?? []);

    /// <summary>What an agent requires of a model under a profile. A profile's requirement replaces the agent's of the same name.</summary>
    public IReadOnlyList<ModelNeed> RequirementsOf(string agentName, string? profileName)
    {
        _agents.TryGetValue(agentName, out var agent);
        var profile = agent?.Profiles.FirstOrDefault(candidate => candidate.Name == profileName);
        var changed = Needs(profile?.ModelRequirements ?? []);
        return Needs(agent?.ModelRequirements ?? [])
            .Where(need => changed.All(other => other.Name != need.Name))
            .Concat(changed)
            .ToList();
    }

    /// <summary>The allocation as recorded in its event, with the requirements it was chosen by.</summary>
    public static string Describe(ModelAllocation allocation, IReadOnlyList<ModelNeed> requirements) => JsonSerializer.Serialize(
        new
        {
            allocation.CatalogVersion,
            allocation.Objective,
            Requirements = requirements.Select(need => (need.Required ? "require " : "prefer ") + need.Name + (need.Comparison is null ? "" : " " + need.Comparison)),
            allocation.Candidates,
            allocation.Excluded,
            allocation.EvaluatorPlan,
        },
        JsonSerializerOptions.Web);

    internal static List<ModelNeed> Needs(IReadOnlyList<CsmModelRequirement> requirements) => requirements
        .Select(requirement =>
        {
            var source = requirement.ValueSource?.Trim();
            if (source is not null && source.StartsWith(requirement.Name, StringComparison.Ordinal))
            {
                source = source[requirement.Name.Length..].Trim();
            }

            return new ModelNeed(requirement.Kind == "Require", requirement.Name, string.IsNullOrEmpty(source) ? null : source);
        })
        .ToList();

    private static string Callee(string source)
    {
        var open = source.IndexOf('(');
        return (open < 0 ? source : source[..open]).Trim();
    }
}
