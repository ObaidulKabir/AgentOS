using System.Text.Json;
using AgentOS.Resources;

namespace AgentOS.Agent.Quality;

/// <summary>
/// A contract bound to a work item's gate, as the quality engine runs it (ADR-0044). <see cref="Engine"/> is the quality engine's
/// principal, which records every result. <see cref="Judges"/> are the offerings a model evaluator may be chosen from.
/// </summary>
public sealed record GateDefinition(
    string Contract,
    string Engine,
    IReadOnlyList<GateArgument> Arguments,
    IReadOnlyList<GateCriterion> Criteria,
    int MaxRevisions,
    int InconclusiveRetries,
    OfferingCatalog? Judges = null)
{
    /// <summary>The declared type of what the contract judges, so that its criteria read it as text and can name one field. Null for text.</summary>
    public IDeclaredResult? Subject { get; init; }
}

/// <summary>A contract parameter bound to an artifact or to the execution's original input.</summary>
public sealed record GateArgument(string Parameter, string? WorkItemName)
{
    public bool ReadsExecutionInput { get; init; }

    /// <summary>The declared type of that artifact. Null for text.</summary>
    public IDeclaredResult? Type { get; init; }
}

/// <summary>
/// One criterion in the form <c>Evaluator(args) op threshold</c> (ADR-0044 decision 3). <see cref="Evaluation"/> is null when it
/// cannot run, and <see cref="NotRunnable"/> says why; its result is then <c>Inconclusive</c>.
/// </summary>
public sealed record GateCriterion(
    string Name,
    bool Mandatory,
    string Source,
    string Evaluator,
    IReadOnlyList<string> Arguments,
    string Operator,
    decimal Threshold,
    GateEvaluation? Evaluation,
    string? NotRunnable = null)
{
    /// <summary>The name a criterion gives what its contract judges.</summary>
    public const string Subject = "subject";

    /// <summary>
    /// The argument that is judged: <c>subject</c>, or the first field of it, such as <c>subject.sections</c>, when no argument names it
    /// whole (ADR-0065, point 7).
    /// </summary>
    public string SubjectArgument =>
        Arguments.Contains(Subject) ? Subject : Arguments.FirstOrDefault(argument => argument.StartsWith(Subject + ".", StringComparison.Ordinal)) ?? Subject;

    /// <summary>What the evaluator reads beside it, in order: the contract's parameters, fields of them, and any other field of the subject.</summary>
    public IEnumerable<string> InputArguments => Arguments.Where(argument => argument != SubjectArgument);

    /// <summary>Deterministic criteria run before model criteria (ADR-0031 rule 1).</summary>
    public int Cost => Evaluation is ModelEvaluation ? 1 : 0;

    public bool Meets(decimal score) => Operator switch
    {
        "==" => score == Threshold,
        "!=" => score != Threshold,
        "<" => score < Threshold,
        "<=" => score <= Threshold,
        ">" => score > Threshold,
        ">=" => score >= Threshold,
        _ => false,
    };
}

/// <summary>How a criterion's evaluator runs.</summary>
public abstract record GateEvaluation;

/// <summary>A built-in deterministic evaluator the deployment bound to the declared one (ADR-0044 decision 4).</summary>
public sealed record BuiltInEvaluation(IBuiltInEvaluator Implementation, IReadOnlyDictionary<string, JsonElement> Settings) : GateEvaluation;

/// <summary>
/// A model evaluator (ADR-0044 decision 5): its rubric, what its model needs, the independence its judge needs, and the lower
/// bound of its measured agreement for the calibrated offering, when a calibration record exists.
/// </summary>
public sealed record ModelEvaluation(
    string Rubric, IReadOnlyList<ModelNeed> Needs, string Independence, decimal? AgreementLowerBound,
    string? CalibratedOffering = null) : GateEvaluation;
