using AgentOS.Agent.Quality;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Results;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;

namespace AgentOS.Runtime.Services;

/// <summary>The declared result type of a work item, as the loop, the quality engine and later steps use it (ADR-0065).</summary>
public sealed class DeclaredResult : IDeclaredResult
{
    private DeclaredResult(ResultType type) => Type = type;

    public ResultType Type { get; }

    public string Name => Type.Name;

    public bool IsJson => Type.IsJson;

    public string Schema => Type.Schema;

    /// <summary>
    /// The result type of each work item in <paramref name="plan"/> whose answer is checked. One that returns plain text is left out. So is
    /// one whose type no answer can have, which the compiler refuses in new source: a package built before it did still runs as it was built,
    /// and <paramref name="warnings"/> says that its answer is not checked.
    /// </summary>
    public static IReadOnlyDictionary<string, DeclaredResult> Of(CompiledModule compiled, IReadOnlyList<DeclaredWorkItem> plan, List<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(plan);
        var results = new Dictionary<string, DeclaredResult>(StringComparer.Ordinal);
        foreach (var item in plan)
        {
            var capability = compiled.Nodes.OfType<CapabilityCsm>().FirstOrDefault(c => c.Id == item.CapabilityId || c.Name == item.CapabilityId);
            if (capability is null)
            {
                continue;
            }

            if (!ResultType.TryCreate(compiled, capability.ReturnType, out var type, out var reason))
            {
                warnings?.Add($"the answer of work item '{item.WorkItemName}' is not checked against its declared type: {reason}");
            }
            else if (!type.IsPlainText)
            {
                results[item.WorkItemName] = new DeclaredResult(type);
            }
        }

        return results;
    }

    /// <summary>
    /// Reports each argument that looks inside a result and cannot be given one field of it. The compiler refuses it in new source; a
    /// package built before it did is still given the whole result.
    /// </summary>
    public static void WarnOfUnreadableFields(IReadOnlyList<DeclaredWorkItem> plan, IReadOnlyDictionary<string, DeclaredResult> results, List<string> warnings)
    {
        foreach (var item in plan)
        {
            foreach (var source in item.ArgumentSources)
            {
                var named = WorkInputs.NamesIn(source).Where(item.DependsOn.Contains).Distinct().ToArray();
                if (named.Length == 0 || IsWholeResult(source)
                    || (WorkInputs.FieldOf(source) is { } field && results.TryGetValue(field.Work, out var type) && type.HasField(field.Path)))
                {
                    continue;
                }

                warnings.Add($"argument '{source}' of work item '{item.WorkItemName}' names no field that can be read, so its agent is given the whole result of '{string.Join("' and '", named)}'");
            }
        }
    }

    private static bool IsWholeResult(string source)
    {
        var diagnostics = new DiagnosticBag();
        var expression = Parser.ParseStandaloneExpression(source, diagnostics);
        return !diagnostics.HasErrors && ContractReferences.FieldPath(expression) is { Path: [] or ["output"] };
    }

    public bool HasField(IReadOnlyList<string> path) => Type.TryField(path, out _, out _);

    public DeclaredResultCheck Check(string answer)
    {
        var check = Type.Check(answer);
        return new DeclaredResultCheck(check.Published, check.Problems.Select(problem => problem.ToString()).ToArray(), check.UndeclaredFields);
    }

    public string ReadableText(string published)
    {
        try
        {
            return Type.ReadableText(published);
        }
        catch (ArgumentException)
        {
            // Published for another type of this name, by an earlier version of the application. Its JSON is still what was accepted.
            return published;
        }
    }

    public bool TryField(string published, IReadOnlyList<string> path, bool readable, out string? value)
    {
        value = "";
        if (!Type.TryField(path, out var field, out _))
        {
            return false;
        }

        try
        {
            value = readable ? Type.ReadableField(published, field) : Type.FieldValue(published, field);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>A step names one field of a result that was not checked against its declared type, so the field cannot be read (ADR-0065).</summary>
public sealed class UnreadableFieldException(string message) : InvalidOperationException(message);
