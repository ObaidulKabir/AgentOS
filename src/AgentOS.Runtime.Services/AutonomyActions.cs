using AgentOS.Kernel.Admission;

namespace AgentOS.Runtime.Services;

/// <summary>How an AOL autonomy or policy verb is enforced (ADR-0037).</summary>
public enum VerbEnforcement
{
    /// <summary>Checked at admission under <see cref="AutonomyAction.Key"/>.</summary>
    Admission,

    /// <summary>Has a key, but no admitted command is checked under it yet.</summary>
    NotYet,

    /// <summary>A spend limit: the budget stage's concern, never an autonomy key.</summary>
    Budget,

    /// <summary>Not an action AOL defines.</summary>
    Unknown,
}

public sealed record AutonomyAction(string Verb, string? Key, VerbEnforcement Enforcement);

/// <summary>
/// The ADR-0037 table: the admission action key each AOL autonomy and policy verb is checked
/// under. A verb becomes <see cref="VerbEnforcement.Admission"/> in the same change that adds the
/// admitted command it governs.
/// </summary>
public static class AutonomyActions
{
    public const string CapabilityInvoke = "capability.invoke";

    private static readonly Dictionary<string, (string Key, VerbEnforcement Enforcement)> Table = new(StringComparer.Ordinal)
    {
        ["start"] = (AdmissionActions.StartExecution, VerbEnforcement.Admission),
        ["cancel"] = (AdmissionActions.CancelExecution, VerbEnforcement.Admission),
        ["publish"] = (AdmissionActions.PublishArtifact, VerbEnforcement.Admission),
        ["call"] = (AdmissionActions.ModelCall, VerbEnforcement.Admission),
        ["step"] = (AdmissionActions.RecordStep, VerbEnforcement.Admission),
        ["complete"] = (AdmissionActions.CompleteExecution, VerbEnforcement.Admission),
        ["fail"] = (AdmissionActions.FailExecution, VerbEnforcement.Admission),
        ["tools"] = (CapabilityInvoke, VerbEnforcement.NotYet),
        ["delegate"] = ("coordination.delegate", VerbEnforcement.NotYet),
        ["message"] = ("coordination.message", VerbEnforcement.NotYet),
        ["split"] = ("work.split", VerbEnforcement.NotYet),
        ["allocate"] = ("resource.allocate", VerbEnforcement.NotYet),
    };

    /// <summary>
    /// Resolves the action text of one rule, such as <c>call</c>, <c>call WebSearch</c> or
    /// <c>spend &lt;= 2 USD per assignment</c>. A bare <c>call</c> is a model call; a call that
    /// names a capability invokes that capability, which is a different action.
    /// </summary>
    public static AutonomyAction Resolve(string action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var words = action.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = words.Length == 0 ? "" : words[0];
        if (verb == "spend")
        {
            return new AutonomyAction(verb, null, VerbEnforcement.Budget);
        }

        if (verb == "call" && words.Length > 1)
        {
            return new AutonomyAction(verb, CapabilityInvoke, VerbEnforcement.NotYet);
        }

        return Table.TryGetValue(verb, out var entry)
            ? new AutonomyAction(verb, entry.Key, entry.Enforcement)
            : new AutonomyAction(verb, null, VerbEnforcement.Unknown);
    }
}
