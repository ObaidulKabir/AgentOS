using System.Security.Cryptography;
using System.Text;
using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Language.Csm;

namespace AgentOS.EventFabric;

/// <summary>
/// Compiles an application's <see cref="CsmReaction"/> list into the subscription table the
/// <see cref="ReactionDispatcher"/> runs (Runtime §5.2, ADR-0047). Any guard the runtime cannot
/// evaluate and any reaction command whose subsystem does not exist yet is reported by name in
/// <paramref name="warnings"/>, so an author is never led to think it runs.
/// </summary>
public static class ReactionCompiler
{
    public static IReadOnlyList<CompiledReaction> Compile(
        string applicationName,
        IReadOnlyList<CsmReaction> reactions,
        IReadOnlyCollection<DeclaredProfile> declaredProfiles,
        decimal? warnAt,
        List<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(applicationName);
        ArgumentNullException.ThrowIfNull(reactions);
        ArgumentNullException.ThrowIfNull(declaredProfiles);
        ArgumentNullException.ThrowIfNull(warnings);

        var profiles = declaredProfiles.ToHashSet();
        var seenSignatures = new Dictionary<string, int>(StringComparer.Ordinal);
        var compiled = new List<CompiledReaction>(reactions.Count);

        foreach (var reaction in reactions)
        {
            var signature = CanonicalSignature(applicationName, reaction);
            var occurrence = seenSignatures.GetValueOrDefault(signature);
            seenSignatures[signature] = occurrence + 1;
            var id = ComputeId(signature, occurrence);

            var (guard, guardWarning) = ReactionGuard.Compile(reaction.WhereSource);
            if (guardWarning is not null)
            {
                warnings.Add($"reaction 'on {reaction.EventType} where {reaction.WhereSource}' guard cannot be evaluated: {guardWarning}; this reaction will not fire");
            }

            var statements = new List<ReactionStatement>();
            for (var i = 0; i < reaction.Commands.Count; i++)
            {
                var position = i + 1;
                var command = reaction.Commands[i];
                if (TryCompileCommand(reaction.EventType, command, profiles, warnings, out var action))
                {
                    statements.Add(new ReactionStatement(position, action!));
                }
            }

            if (reaction.EventType == EventTypes.BudgetThresholdReached && warnAt is null && statements.Count > 0 && guard.IsEvaluable)
            {
                warnings.Add($"reaction 'on {reaction.EventType}' never fires: the budget declares no 'warn at' percentage");
            }

            compiled.Add(new CompiledReaction(id, reaction.EventType, guard, statements));
        }

        return compiled;
    }

    private static bool TryCompileCommand(
        string eventType,
        CsmCommand command,
        HashSet<DeclaredProfile> profiles,
        List<string> warnings,
        out ReactionAction? action)
    {
        action = null;
        switch (command.Kind)
        {
            case "switch":
                if (command.Args.Count == 2 && profiles.Contains(new DeclaredProfile(command.Args[0], command.Args[1])))
                {
                    action = new SwitchProfileAction(command.Args[0], command.Args[1]);
                    return true;
                }

                var label = command.Args.Count == 2
                    ? $"switch {command.Args[0]} to profile {command.Args[1]}"
                    : FormatCommand(command);
                warnings.Add($"reaction command '{label}' is not run yet: agent profile is not declared");
                return false;

            case "cancel":
                if (command.Args.Count == 0 || (command.Args.Count == 1 && command.Args[0] == "execution"))
                {
                    action = new CancelExecutionAction($"Cancelled by reaction on {eventType}.");
                    return true;
                }

                warnings.Add($"reaction command '{FormatCommand(command)}' is not run yet: cancelling an individual target is not built yet");
                return false;

            case "notify":
                warnings.Add($"reaction command '{FormatCommand(command)}' is not run yet: notifications are not built yet");
                return false;

            case "activate":
                warnings.Add($"reaction command '{FormatCommand(command)}' is not run yet: dynamic objective activation is not built yet");
                return false;

            case "assign":
                var assignText = command.Args.Count == 2
                    ? $"assign {command.Args[0]} to {command.Args[1]}"
                    : FormatCommand(command);
                warnings.Add($"reaction command '{assignText}' is not run yet: dynamic work assignment is not built yet");
                return false;

            case "request revision":
                var revisionText = command.Args.Count == 1
                    ? $"request revision of {command.Args[0]}"
                    : FormatCommand(command);
                warnings.Add($"reaction command '{revisionText}' is not run yet: reaction-driven revision is not built yet");
                return false;

            case "suspend":
                warnings.Add($"reaction command '{FormatCommand(command)}' is not run yet: execution suspension is not built yet");
                return false;

            case "resume":
                warnings.Add($"reaction command '{FormatCommand(command)}' is not run yet: execution resumption is not built yet");
                return false;

            case "reoptimize":
                warnings.Add($"reaction command '{FormatCommand(command)}' is not run yet: dynamic reoptimization is not built yet");
                return false;

            default:
                warnings.Add($"reaction command '{FormatCommand(command)}' is not run yet");
                return false;
        }
    }

    private static string FormatCommand(CsmCommand command) =>
        command.Args.Count == 0 ? command.Kind : $"{command.Kind} {string.Join(' ', command.Args)}";

    private static string CanonicalSignature(string applicationName, CsmReaction reaction)
    {
        var sb = new StringBuilder();
        sb.Append(applicationName).Append('\n')
            .Append(reaction.EventType).Append('\n')
            .Append(reaction.WhereSource ?? "").Append('\n');
        foreach (var command in reaction.Commands)
        {
            sb.Append(command.Kind);
            foreach (var arg in command.Args)
            {
                sb.Append(' ').Append(arg);
            }

            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static string ComputeId(string signature, int occurrence)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{signature}#{occurrence}"));
        return Convert.ToHexStringLower(bytes, 0, 8);
    }
}
