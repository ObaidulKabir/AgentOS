using System.Globalization;
using AgentOS.Kernel.Admission;
using AgentOS.Language.Semantics;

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
/// <param name="Role">The role an <c>ask by role &lt;role&gt;</c> rule names: who may answer (ADR-0056).</param>
public sealed record AutonomyAction(
    string Verb, string? Key, VerbEnforcement Enforcement, string? Limit = null, int? Bound = null, string? Role = null, TimeSpan? AskTimeout = null);

/// <summary>
/// The ADR-0037 table: the admission action key each AOL autonomy and policy verb is checked
/// under. A verb becomes <see cref="VerbEnforcement.Admission"/> in the same change that adds the
/// admitted command it governs.
/// </summary>
public static class AutonomyActions
{
    public const string CapabilityInvoke = "capability.invoke";

    private const string NoFileTools = "agents have no workspace file tools yet, so no admitted command reads or writes a workspace";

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
        ["ask"] = (AdmissionActions.Ask, VerbEnforcement.Admission),
        ["run"] = (AdmissionActions.CommandRun, VerbEnforcement.Admission),
        ["read"] = (AdmissionActions.ReadInternal, VerbEnforcement.NotYet),
        ["write"] = (AdmissionActions.WriteInternal, VerbEnforcement.NotYet),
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

        // An ask rule reads 'ask by role <role>' (ADR-0056, decision 8); the role is who may answer. A bare 'ask' names none.
        if (verb == "ask" && words.Length > 1)
        {
            return Checker.TryReadAskRule(words, out var role, out var timeout)
                ? new AutonomyAction(verb, AdmissionActions.Ask, VerbEnforcement.Admission, Role: role, AskTimeout: timeout)
                : new AutonomyAction(verb, AdmissionActions.Ask, VerbEnforcement.NotYet, "an ask rule reads 'ask by role <role>' with an optional positive 'within 30m'");
        }

        // Sandbox verbs (ADR-0058, decisions 4 and 5): 'run <Command>', 'read <Workspace>', 'write <Workspace>'.
        if (verb == "run" && words.Length > 1)
        {
            return words.Length == 2
                ? new AutonomyAction(verb, AdmissionActions.RunCommand(words[1]), VerbEnforcement.Admission)
                : new AutonomyAction(verb, AdmissionActions.CommandRun, VerbEnforcement.NotYet, "a run rule reads 'run <Command>'");
        }

        if (verb == "read" && words.Length > 1)
        {
            return words.Length == 2
                ? new AutonomyAction(verb, AdmissionActions.ReadWorkspace(words[1]), VerbEnforcement.NotYet, NoFileTools)
                : new AutonomyAction(verb, AdmissionActions.ReadInternal, VerbEnforcement.NotYet, "a read rule reads 'read <Workspace>'");
        }

        if (verb == "write" && words.Length > 1)
        {
            return words.Length == 2
                ? new AutonomyAction(verb, AdmissionActions.WriteWorkspace(words[1]), VerbEnforcement.NotYet, NoFileTools)
                : new AutonomyAction(verb, AdmissionActions.WriteInternal, VerbEnforcement.NotYet, "a write rule reads 'write <Workspace>'");
        }

        // A rule for one tool is checked under that tool's own key, together with the rules for all tools (ADR-0064, point 1).
        if (verb == "call" && words.Length > 1)
        {
            return words.Length == 2
                ? new AutonomyAction(verb, AdmissionActions.InvokeTool(words[1]), VerbEnforcement.Admission)
                : new AutonomyAction(verb, CapabilityInvoke, VerbEnforcement.NotYet, "a rule for one tool reads 'call <Capability>'");
        }

        // A bare 'tools' covers every tool. An effect filter narrows it, and the kernel does not check effect classes.
        if (verb == "tools" && words.Length > 1)
        {
            return new AutonomyAction(verb, CapabilityInvoke, VerbEnforcement.NotYet, words is [_, "with", "effects", ..]
                ? "the kernel does not check effect classes yet, so a rule with an effect filter is not installed"
                : "a rule for every tool reads 'tools', and a rule for one reads 'call <Capability>'");
        }

        return Table.TryGetValue(verb, out var entry)
            ? new AutonomyAction(verb, entry.Key, entry.Enforcement)
            : new AutonomyAction(verb, null, VerbEnforcement.Unknown);
    }
}
