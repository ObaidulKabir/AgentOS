using System.Globalization;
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

/// <summary>
/// One resolved rule. <see cref="Limit"/> says why a <see cref="VerbEnforcement.NotYet"/> rule cannot be installed
/// under its key, when the key alone would widen or over-restrict it.
/// </summary>
/// <param name="Limit">Why a rule is not enforced, when it is not.</param>
/// <param name="Bound">A numeric bound the rule carries, such as the depth of <c>split depth &lt;= 1</c> (ADR-0043).</param>
public sealed record AutonomyAction(string Verb, string? Key, VerbEnforcement Enforcement, string? Limit = null, int? Bound = null);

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
        ["switch"] = (AdmissionActions.SwitchProfile, VerbEnforcement.Admission),
        ["publish"] = (AdmissionActions.PublishArtifact, VerbEnforcement.Admission),
        ["call"] = (AdmissionActions.ModelCall, VerbEnforcement.Admission),
        ["step"] = (AdmissionActions.RecordStep, VerbEnforcement.Admission),
        ["complete"] = (AdmissionActions.CompleteExecution, VerbEnforcement.Admission),
        ["fail"] = (AdmissionActions.FailExecution, VerbEnforcement.Admission),
        ["tools"] = (CapabilityInvoke, VerbEnforcement.Admission),
        ["delegate"] = (AdmissionActions.Delegate, VerbEnforcement.Admission),
        ["message"] = ("coordination.message", VerbEnforcement.NotYet),
        ["split"] = (AdmissionActions.WorkSplit, VerbEnforcement.Admission),
        ["allocate"] = ("resource.allocate", VerbEnforcement.Admission),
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

        // A bare `tools` covers every capability, so it installs under the key. A named capability or an effect
        // filter narrows the key, and the kernel cannot narrow a rule yet, so it is reported rather than installed.
        // A rule for one recipient is checked under that recipient's own key, so narrowing it is exact (ADR-0042).
        if (verb == "message" && words.Length > 1)
        {
            return new AutonomyAction(verb, AdmissionActions.MessageTo(words[1]), VerbEnforcement.Admission);
        }

        // A split rule reads 'split depth <= N' (AOL §2); the depth is its bound. A bare 'split' carries none (ADR-0043).
        if (verb == "split" && words.Length > 1)
        {
            return words.Length == 4 && words[1] == "depth" && words[2] == "<="
                && int.TryParse(words[3], NumberStyles.None, CultureInfo.InvariantCulture, out var depth)
                ? new AutonomyAction(verb, AdmissionActions.WorkSplit, VerbEnforcement.Admission, null, depth)
                : new AutonomyAction(verb, AdmissionActions.WorkSplit, VerbEnforcement.NotYet, "a split rule reads 'split depth <= N'");
        }

        // A delegate rule reads 'delegate depth <= N' (ADR-0051, rule 4); the depth is its bound. A bare 'delegate' carries none.
        if (verb == "delegate" && words.Length > 1)
        {
            return words.Length == 4 && words[1] == "depth" && words[2] == "<="
                && int.TryParse(words[3], NumberStyles.None, CultureInfo.InvariantCulture, out var delegateDepth)
                ? new AutonomyAction(verb, AdmissionActions.Delegate, VerbEnforcement.Admission, null, delegateDepth)
                : new AutonomyAction(verb, AdmissionActions.Delegate, VerbEnforcement.NotYet, "a delegate rule reads 'delegate depth <= N'");
        }

        if (verb == "call" && words.Length > 1)
        {
            return new AutonomyAction(verb, CapabilityInvoke, VerbEnforcement.NotYet,
                "the kernel checks capability.invoke for every capability, so a rule for one capability is not installed yet");
        }

        if (verb == "tools" && words.Length > 1)
        {
            return new AutonomyAction(verb, CapabilityInvoke, VerbEnforcement.NotYet,
                "the kernel does not check effect classes yet, so a rule with an effect filter is not installed");
        }

        return Table.TryGetValue(verb, out var entry)
            ? new AutonomyAction(verb, entry.Key, entry.Enforcement)
            : new AutonomyAction(verb, null, VerbEnforcement.Unknown);
    }
}
