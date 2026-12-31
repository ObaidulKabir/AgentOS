using AgentOS.Abstractions;

namespace AgentOS.Agent.Quality;

/// <summary>
/// The outcome an objective declares, as a run records and checks it (ADR-0063). <see cref="Declaration"/> is stored when the
/// execution starts. <see cref="Contract"/> is how the quality engine judges it, and is null when the outcome has no contract.
/// <see cref="ReserveUsd"/> and <see cref="OutputLimits"/> hold budget for each judge call, as for a work item's calls.
/// <see cref="MaxFailedAttempts"/> is the declared attempt limit for those judge calls, or null for the host default.
/// </summary>
public sealed record OutcomeCheck(
    OutcomeDeclaration Declaration,
    GateDefinition? Contract = null,
    decimal? ReserveUsd = null,
    IReadOnlyDictionary<string, long>? OutputLimits = null,
    int? MaxFailedAttempts = null);
