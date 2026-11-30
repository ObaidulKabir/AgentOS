using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Language.Ast;
using AgentOS.Persistence;
using AgentOS.Runtime.Services;
using AgentOS.Language.Csm;
using AgentOS.Language.Diagnostics;
using AgentOS.Language.Evaluation;
using AgentOS.Language.Formatting;
using AgentOS.Language.Semantics;
using AgentOS.Language.Syntax;

namespace AgentOS.Cli;

/// <summary>
/// The <c>aos</c> CLI's actual logic (AOL §12.1), kept separate from <see cref="Program"/> so it
/// can be tested in-process against <see cref="TextWriter"/>s instead of spawning a process.
/// Implements <c>check</c>, <c>build</c>, <c>fmt</c>, <c>test</c> and <c>run --local</c>.
/// <c>publish</c>, <c>deploy</c> and <c>explain</c> are not implemented.
/// </summary>
public static class Cli
{
    private const string Usage = """
        aos: AgentOS CLI

        Usage:
          aos check <file.aol>              Parse and check a module; print diagnostics.
          aos build <file.aol> [-o <path>]   Check, then lower to the CSM and print its
                                             canonical JSON (to <path> if given, else stdout).
          aos fmt <file.aol> [-o <path>]     Print the canonical form of a module (parse-only).
          aos test <file.aol>                Check, then run the module's 'test' declarations.
          aos run --local <file.aol> --offering <id> --input <text> --recording <file> [--execution <id>]
                                         Run the first achievement objective's work items with a
                                         pinned, recorded model response (independent items run
                                         concurrently), complete the execution, then print the
                                         admitted events. The same --execution resumes that
                                         execution. Set AGENTOS_POSTGRES to keep the execution
                                         after the process exits.
          aos --help                        Show this message.

        Not yet implemented: publish, deploy, explain.
        """;

    public static async Task<int> RunAsync(
        string[] args, TextWriter stdout, TextWriter stderr, IExecutionStore? store = null, CancellationToken cancellationToken = default)
    {
        if (args.Length == 0)
        {
            stderr.WriteLine(Usage);
            return 2;
        }
        if (args[0] is "--help" or "-h")
        {
            stdout.WriteLine(Usage);
            return 0;
        }

        var rest = args[1..];
        return args[0] switch
        {
            "check" => RunCheck(rest, stdout, stderr),
            "build" => RunBuild(rest, stdout, stderr),
            "fmt" => RunFmt(rest, stdout, stderr),
            "test" => RunTest(rest, stdout, stderr),
            "run" => await RunLocalAsync(rest, stdout, stderr, store, cancellationToken).ConfigureAwait(false),
            var other => Unknown(other, stderr),
        };
    }

    private static int Unknown(string command, TextWriter stderr)
    {
        stderr.WriteLine($"aos: unknown command '{command}'");
        stderr.WriteLine(Usage);
        return 2;
    }

    private static int RunCheck(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (!TryReadSourceFile(args, stderr, out var path, out var source))
            return path is null ? 2 : 3;

        var (diagnostics, _, _) = CheckFile(path!, source!);
        PrintDiagnostics(diagnostics, path!, stdout);
        return diagnostics.HasErrors ? 1 : 0;
    }

    private static int RunBuild(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? outputPath = null;
        var positional = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "-o")
            {
                if (i + 1 >= args.Length) { stderr.WriteLine("aos: -o needs a path"); return 2; }
                outputPath = args[++i];
            }
            else positional.Add(args[i]);
        }

        if (!TryReadSourceFile(positional.ToArray(), stderr, out var path, out var source))
            return path is null ? 2 : 3;

        var (diagnostics, module, binder) = CheckFile(path!, source!);
        PrintDiagnostics(diagnostics, path!, stderr);
        if (diagnostics.HasErrors)
        {
            stderr.WriteLine("aos: build failed — fix the errors above");
            return 1;
        }

        var compiled = Lowering.Lower(module!, binder!);
        var json = CanonicalJson.Serialize(compiled);

        if (outputPath is null)
        {
            stdout.WriteLine(json);
        }
        else
        {
            File.WriteAllText(outputPath, json);
            stderr.WriteLine($"aos: wrote {compiled.Nodes.Count} node(s) to {outputPath}");
        }
        return 0;
    }

    private static int RunTest(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (!TryReadSourceFile(args, stderr, out var path, out var source))
            return path is null ? 2 : 3;

        var (diagnostics, module, _) = CheckFile(path!, source!);
        PrintDiagnostics(diagnostics, path!, stderr);
        if (diagnostics.HasErrors)
        {
            stderr.WriteLine("aos: cannot run tests — fix the errors above");
            return 1;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(path!)) ?? ".";
        var results = TestRunner.Run(module!, directory);
        if (results.Count == 0)
        {
            stdout.WriteLine("aos: no test declarations found");
            return 0;
        }

        int failed = 0;
        foreach (var r in results)
        {
            stdout.WriteLine($"[{(r.Passed ? "PASS" : "FAIL")}] {r.Description}" + (r.FailureReason is null ? "" : $": {r.FailureReason}"));
            if (!r.Passed) failed++;
        }
        stdout.WriteLine($"{results.Count - failed}/{results.Count} passed");
        return failed == 0 ? 0 : 1;
    }

    private static async Task<int> RunLocalAsync(string[] args, TextWriter stdout, TextWriter stderr, IExecutionStore? store, CancellationToken cancellationToken)
    {
        string? file = null;
        string? offering = null;
        string? input = null;
        string? recordingPath = null;
        string? execution = null;
        var local = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--local":
                    local = true;
                    break;
                case "--offering":
                    if (!TakeValue(args, ref i, out offering))
                    {
                        stderr.WriteLine("aos: --offering needs a value");
                        return 2;
                    }
                    break;
                case "--input":
                    if (!TakeValue(args, ref i, out input))
                    {
                        stderr.WriteLine("aos: --input needs a value");
                        return 2;
                    }
                    break;
                case "--recording":
                    if (!TakeValue(args, ref i, out recordingPath))
                    {
                        stderr.WriteLine("aos: --recording needs a path");
                        return 2;
                    }
                    break;
                case "--execution":
                    if (!TakeValue(args, ref i, out execution) || string.IsNullOrWhiteSpace(execution))
                    {
                        stderr.WriteLine("aos: --execution needs an id");
                        return 2;
                    }
                    break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        stderr.WriteLine($"aos: unknown option '{args[i]}'");
                        return 2;
                    }
                    if (file is not null)
                    {
                        stderr.WriteLine("aos: expected exactly one file argument");
                        return 2;
                    }
                    file = args[i];
                    break;
            }
        }

        if (!local)
        {
            stderr.WriteLine("aos: run currently requires --local");
            return 2;
        }
        if (file is null || offering is null || input is null || recordingPath is null)
        {
            stderr.WriteLine("aos: run --local needs a file, --offering, --input and --recording");
            return 2;
        }
        if (!File.Exists(file))
        {
            stderr.WriteLine($"aos: file not found: {file}");
            return 3;
        }
        if (!File.Exists(recordingPath))
        {
            stderr.WriteLine($"aos: file not found: {recordingPath}");
            return 3;
        }

        var source = File.ReadAllText(file);
        var (diagnostics, module, binder) = CheckFile(file, source);
        if (diagnostics.Diagnostics.Count > 0)
        {
            PrintDiagnostics(diagnostics, file, stderr);
        }
        if (diagnostics.HasErrors || module is null || binder is null)
        {
            stderr.WriteLine("aos: run failed — fix the errors above");
            return 1;
        }

        var compiled = Lowering.Lower(module, binder);
        var plan = DeclaredWork.AchievementPlan(compiled);
        if (plan is null)
        {
            stderr.WriteLine("aos: work items have a dependency cycle");
            return 1;
        }
        if (plan.Count == 0)
        {
            stderr.WriteLine("aos: module has no achievement work item");
            return 1;
        }

        var tenant = new TenantId("local");
        var issuer = new Principal(new PrincipalId("aos-local"), CommandOrigin.System);
        var known = new List<PrincipalId> { issuer.Id };
        var grants = new List<Grant>
        {
            new(tenant, issuer.Id, AdmissionActions.StartExecution),
            new(tenant, issuer.Id, AdmissionActions.PublishArtifact),
            new(tenant, issuer.Id, AdmissionActions.ModelCall),
            new(tenant, issuer.Id, AdmissionActions.RecordStep),
            new(tenant, issuer.Id, AdmissionActions.CompleteExecution),
            new(tenant, issuer.Id, AdmissionActions.FailExecution),
        };
        var autonomy = new List<AutonomyConstraint>();
        var policies = new List<PolicyConstraint>();
        var modelCalls = new List<ModelCallBudgetRule>();
        foreach (var name in plan.Select(item => item.Assignee).Distinct())
        {
            var agentId = new PrincipalId(name);
            known.Add(agentId);
            grants.Add(new Grant(tenant, agentId, AdmissionActions.ModelCall));
            grants.Add(new Grant(tenant, agentId, AdmissionActions.PublishArtifact));
            var definition = compiled.Nodes.OfType<AgentDefinitionCsm>().FirstOrDefault(agent => agent.Name == name);
            foreach (var rule in definition?.EffectiveAutonomy ?? [])
            {
                if (!TryGovernedRule(rule.Verdict, rule.Action, rule.WhereSource, out var verdict, out var key))
                {
                    continue;
                }

                autonomy.Add(new AutonomyConstraint(agentId, key, verdict));
            }
        }

        var application = compiled.Nodes.OfType<ApplicationVersionCsm>().FirstOrDefault();
        foreach (var policy in application?.Policies ?? [])
        {
            foreach (var rule in policy.Rules)
            {
                if (!TryGovernedRule(rule.Verdict, rule.Action, rule.WhereSource, out var verdict, out var key))
                {
                    continue;
                }

                policies.Add(new PolicyConstraint(key, verdict));
            }
        }

        foreach (var limit in application?.BudgetLimits ?? [])
        {
            if (!limit.IsUpperBound)
            {
                continue;
            }

            if (limit.Dimension != "modelCalls")
            {
                stderr.WriteLine($"aos: warning: budget limit '{limit.Dimension} <= {limit.LimitSource}' is not enforced by run --local");
                continue;
            }

            var readable = long.TryParse(
                limit.LimitSource.Trim(),
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var hard);
            modelCalls.Add(new ModelCallBudgetRule(readable && hard >= 0 ? hard : null));
        }

        var catalog = new AdmissionCatalog(known, grants, autonomy, policies, modelCalls);
        var ownsStore = store is null;
        store ??= await OpenStoreAsync(stderr, cancellationToken).ConfigureAwait(false);
        if (store is null)
        {
            return 1;
        }

        try
        {
            return await RunAgainstStoreAsync(store, catalog, tenant, issuer, plan, offering, input, recordingPath, execution, stdout, stderr, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (ownsStore && store is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<int> RunAgainstStoreAsync(
        IExecutionStore store,
        AdmissionCatalog catalog,
        TenantId tenant,
        Principal issuer,
        IReadOnlyList<DeclaredWorkItem> plan,
        string offering,
        string input,
        string recordingPath,
        string? execution,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        var pipeline = new AdmissionPipeline(store, catalog);
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string>
        {
            [offering] = await File.ReadAllTextAsync(recordingPath, cancellationToken).ConfigureAwait(false),
        });
        var executionId = new ExecutionId(string.IsNullOrWhiteSpace(execution) ? Guid.NewGuid().ToString("n") : execution);
        var result = await new LocalWorkRunner(pipeline, gateway).RunPlanAsync(
            tenant,
            issuer,
            executionId,
            new CorrelationId(executionId.Value),
            plan.Select(item => new PlannedWork(
                item.ApplicationName,
                item.WorkItemName,
                item.Assignee,
                item.Instruction,
                item.ArtifactType,
                offering,
                item.DependsOn,
                item.ArgumentSources)).ToArray(),
            input,
            cancellationToken).ConfigureAwait(false);

        var state = result.State;
        if (!result.Completed || state is null)
        {
            stderr.WriteLine($"aos: run failed — {result.Failure}");
            if (state?.Phase == ExecutionPhase.Failed)
            {
                stderr.WriteLine($"aos: execution {executionId.Value} failed and cannot be resumed");
            }

            return 1;
        }

        stdout.WriteLine($"execution {executionId.Value}");
        foreach (var item in plan)
        {
            var artifact = state.Artifacts.FirstOrDefault(a => a.WorkItemName == item.WorkItemName);
            if (artifact is null)
            {
                stderr.WriteLine($"aos: run failed — {item.WorkItemName} did not publish an artifact");
                return 1;
            }

            stdout.WriteLine($"work {item.WorkItemName} by {item.Assignee}");
            stdout.WriteLine($"offering {artifact.OfferingId}");
            stdout.WriteLine(artifact.Content);
        }
        foreach (var happened in await store.ExecutionEventsAsync(executionId, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            stdout.WriteLine($"event {happened.Sequence} {happened.Type}");
        }

        return 0;
    }

    private static async Task<IExecutionStore?> OpenStoreAsync(TextWriter stderr, CancellationToken cancellationToken)
    {
        try
        {
            var connectionString = Environment.GetEnvironmentVariable("AGENTOS_POSTGRES");
            return string.IsNullOrWhiteSpace(connectionString)
                ? new InMemoryExecutionStore()
                : await PostgresExecutionStore.OpenAsync(connectionString, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"aos: could not open the execution store — {ex.Message}");
            return null;
        }
    }

    private static bool TryGovernedRule(
        string verdictName,
        string action,
        string? where,
        out AgentOS.Kernel.Admission.AutonomyVerdict verdict,
        out string key)
    {
        key = "";
        if (!Enum.TryParse(verdictName, out verdict))
        {
            return false;
        }

        var words = action.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return false;
        }

        // A qualified allow is narrower than its bare key, so installing it as the key would widen it (ADR-0005).
        if (verdict == AgentOS.Kernel.Admission.AutonomyVerdict.Allow && (where is not null || words.Length > 1))
        {
            return false;
        }

        key = words[0];
        return true;
    }

    private static bool TakeValue(string[] args, ref int index, out string? value)
    {
        if (index + 1 >= args.Length)
        {
            value = null;
            return false;
        }

        value = args[++index];
        return true;
    }

    /// <summary>Prints the canonical form of a module. Parse-only (no semantic check), so it works on files with checker errors, but refuses files that don't parse.</summary>
    private static int RunFmt(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? outputPath = null;
        var positional = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "-o")
            {
                if (i + 1 >= args.Length) { stderr.WriteLine("aos: -o needs a path"); return 2; }
                outputPath = args[++i];
            }
            else positional.Add(args[i]);
        }

        if (!TryReadSourceFile(positional.ToArray(), stderr, out var path, out var source))
            return path is null ? 2 : 3;

        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source!, diagnostics);
        if (diagnostics.HasErrors)
        {
            PrintDiagnostics(diagnostics, path!, stderr);
            stderr.WriteLine("aos: cannot format a file that does not parse");
            return 1;
        }

        var formatted = ModulePrinter.Print(module);
        if (outputPath is null) stdout.Write(formatted);
        else
        {
            File.WriteAllText(outputPath, formatted);
            stderr.WriteLine($"aos: wrote formatted output to {outputPath}");
        }
        return 0;
    }

    private static bool TryReadSourceFile(string[] args, TextWriter stderr, out string? path, out string? source)
    {
        path = null;
        source = null;
        if (args.Length != 1)
        {
            stderr.WriteLine("aos: expected exactly one file argument");
            return false;
        }
        path = args[0];
        if (!File.Exists(path))
        {
            stderr.WriteLine($"aos: file not found: {path}");
            return false;
        }
        source = File.ReadAllText(path);
        return true;
    }

    private static (DiagnosticBag Diagnostics, ModuleFile? Module, Binder? Binder) CheckFile(string path, string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        return (diagnostics, module, checker.Binder);
    }

    private static void PrintDiagnostics(DiagnosticBag diagnostics, string path, TextWriter writer)
    {
        foreach (var d in diagnostics.Diagnostics)
        {
            string severity = d.Severity switch
            {
                DiagnosticSeverity.Error => "error",
                DiagnosticSeverity.Warning => "warning",
                _ => "info",
            };
            writer.WriteLine($"{path}({d.Span.Line},{d.Span.Column}): {severity} {d.Code}: {d.Message}");
        }
        if (diagnostics.Diagnostics.Count == 0)
            writer.WriteLine($"{path}: no diagnostics");
    }
}
