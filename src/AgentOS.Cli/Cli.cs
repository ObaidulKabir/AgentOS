using AgentOS.Resources;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Agent.Sandbox;
using AgentOS.Compiler.Packaging;
using AgentOS.Gateways.Inference;
using AgentOS.Gateways.Sandbox;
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
/// Implements <c>check</c>, <c>build</c>, <c>fmt</c>, <c>test</c>, <c>mcp</c> and <c>run --local</c>.
/// <c>publish</c>, <c>deploy</c> and <c>explain</c> are not implemented.
/// </summary>
public static class Cli
{
    private const string Usage = """
        aos: AgentOS CLI

        Usage:
          aos check <file.aol>              Parse and check a module; print diagnostics.
          aos build <file.aol> [-o <path>] [--version <semver>] [--csm]
                                             Check, lower and package the module as <module>.aopkg
                                             (or <path>): its canonical CSM, its source and a lock
                                             of their content hashes. --version sets the package's
                                             version (default 0.0.0-dev). --csm prints the canonical
                                             CSM JSON instead (to <path> if given, else stdout).
          aos fmt <file.aol> [-o <path>]     Print the canonical form of a module (parse-only).
          aos test <file.aol>                Check, then run the module's 'test' declarations.
          aos mcp                            Serve AOL docs and read-only language tools over stdio.
          aos calibrate <file.aol> --evaluator <name> --gold <file> --judge <offering> (--recording <file> | --providers <file>) -o <path>
                                             Measure agreement of a model gate criterion with labelled examples.
          aos run --local (<file.aol> | <file.aopkg>) (--offering <id> | --offerings <file>) (--input <text> | --input-file <path>) (--recording <file> | --turns <file> | --providers <file>) [--tools <file>] [--sandbox <file>] [--quality <file>] [--execution <id>] [--profile-offering Agent.profile=<id>]
                                         Run the first achievement objective's work items with one
                                         pinned offering (independent items run concurrently),
                                         complete the execution, then print the admitted events and
                                         how the outcome stands.
                                         --input-file reads the application's input from a UTF-8 file
                                         (removing a byte order mark, keeping line breaks and quotes).
                                         --recording answers every model call from a file, and
                                         --recording <offering>=<file> answers that offering's calls;
                                         --quality binds the gates' evaluators, gives calibration
                                         records and the offerings a model evaluator is chosen from;
                                         --providers calls a real provider, using a JSON file that
                                         maps the offering to its apiBaseUrl, modelId, apiKeyEnv
                                         (the environment variable holding the key) and optional
                                         adapter (openai-compatible or anthropic-messages). The same
                                         --execution resumes that execution with
                                         the input it was started with. Set AGENTOS_POSTGRES to keep
                                         the execution after the process exits. A .aopkg is checked
                                         against its lock and run from its CSM; an altered package
                                         is refused before anything runs.
          aos questions <execution> [--state open|answered|all] [--api <url>] [--token <token>] [--tenant <id>] [--principal <id>]
                                             List open questions on an execution visible to the caller.
          aos answer <execution> <question-id> <text> [--api <url>] [--token <token>] [--tenant <id>] [--principal <id>]
                                             Answer an open question on an execution.
          aos approvals <execution> [--state pending|decided|all] [--api <url>] [--token <token>] [--tenant <id>] [--principal <id>]
                                             List approval requests on an execution that the caller may decide.
          aos approve <execution> <approval-id> [reason] [--api <url>] [--token <token>] [--tenant <id>] [--principal <id>]
                                             Approve a pending request; the parked command is checked again before it takes effect.
          aos refuse <execution> <approval-id> [reason] [--api <url>] [--token <token>] [--tenant <id>] [--principal <id>]
                                             Refuse a pending request; the parked command is never applied.
          aos follow <execution> [--output] [--after <seq>] [--api <url>] [--token <token>] [--tenant <id>] [--principal <id>]
                                             Follow an execution's event stream; --output prints model text as it arrives.
          aos --version                     Show the CLI version.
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
        if (args[0] is "--version" or "-v")
        {
            stdout.WriteLine(VersionString());
            return 0;
        }

        var rest = args[1..];
        return args[0] switch
        {
            "check" => RunCheck(rest, stdout, stderr),
            "build" => RunBuild(rest, stdout, stderr),
            "fmt" => RunFmt(rest, stdout, stderr),
            "test" => RunTest(rest, stdout, stderr),
            "mcp" => await AolMcpCommand.RunAsync(rest, stderr, cancellationToken).ConfigureAwait(false),
            "calibrate" => await CalibrateCommand.RunAsync(rest, stdout, stderr, cancellationToken).ConfigureAwait(false),
            "run" => await RunLocalAsync(rest, stdout, stderr, store, cancellationToken).ConfigureAwait(false),
            "offerings" => await PullOfferingsAsync(rest, stdout, stderr, cancellationToken).ConfigureAwait(false),
            "questions" => await QuestionsCommand.RunListAsync(rest, stdout, stderr, cancellationToken: cancellationToken).ConfigureAwait(false),
            "answer" => await QuestionsCommand.RunAnswerAsync(rest, stdout, stderr, cancellationToken: cancellationToken).ConfigureAwait(false),
            "approvals" => await ApprovalsCommand.RunListAsync(rest, stdout, stderr, cancellationToken: cancellationToken).ConfigureAwait(false),
            "approve" => await ApprovalsCommand.RunApproveAsync(rest, stdout, stderr, cancellationToken: cancellationToken).ConfigureAwait(false),
            "refuse" => await ApprovalsCommand.RunRefuseAsync(rest, stdout, stderr, cancellationToken: cancellationToken).ConfigureAwait(false),
            "follow" => await FollowCommand.RunAsync(rest, stdout, stderr, cancellationToken: cancellationToken).ConfigureAwait(false),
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

        var (diagnostics, module, binder) = CheckSource(source!);
        PrintDiagnostics(diagnostics, path!, stdout);
        if (CheckedWork(diagnostics, module, binder) is { Count: > 0 } work)
        {
            stdout.WriteLine($"aos: each answer of these work items is checked against its declared type before it is published: {string.Join(", ", work.Select(item => $"{item.WorkItem} ({item.Type})"))}");
        }

        return diagnostics.HasErrors ? 1 : 0;
    }

    /// <summary>The work items whose answers must fit a declared type (ADR-0065). Empty when the source has errors.</summary>
    internal static IReadOnlyList<CheckedWorkItem> CheckedWork(DiagnosticBag diagnostics, ModuleFile? module, Binder? binder)
    {
        if (diagnostics.HasErrors || module is null || binder is null)
        {
            return [];
        }

        var compiled = Lowering.Lower(module, binder);
        var plan = DeclaredWork.AchievementPlan(compiled) ?? [];
        var results = DeclaredResult.Of(compiled, plan);
        return plan.Where(item => results.ContainsKey(item.WorkItemName)).Select(item => new CheckedWorkItem(item.WorkItemName, results[item.WorkItemName].Name)).ToArray();
    }

    internal sealed record CheckedWorkItem(string WorkItem, string Type);

    private static int RunBuild(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? outputPath = null;
        string? version = null;
        var csmOnly = false;
        var positional = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "-o")
            {
                if (i + 1 >= args.Length) { stderr.WriteLine("aos: -o needs a path"); return 2; }
                outputPath = args[++i];
            }
            else if (args[i] == "--version")
            {
                if (i + 1 >= args.Length || !PackageLayout.IsVersion(args[i + 1]))
                {
                    stderr.WriteLine("aos: --version needs a semantic version, such as 1.2.0 or 0.1.0-beta.1");
                    return 2;
                }

                version = args[++i];
            }
            else if (args[i] == "--csm") csmOnly = true;
            else positional.Add(args[i]);
        }

        if (csmOnly && version is not null)
        {
            stderr.WriteLine("aos: --version sets a package's version, and --csm writes no package");
            return 2;
        }

        if (!TryReadSourceFile(positional.ToArray(), stderr, out var path, out var source))
            return path is null ? 2 : 3;

        var (diagnostics, module, binder) = CheckSource(source!);
        PrintDiagnostics(diagnostics, path!, stderr);
        if (diagnostics.HasErrors)
        {
            stderr.WriteLine("aos: build failed — fix the errors above");
            return 1;
        }

        var compiled = Lowering.Lower(module!, binder!);
        if (csmOnly)
        {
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

        BuiltPackage package;
        try
        {
            package = ApplicationPackage.Build(module!, compiled, source!, version ?? PackageLayout.DefaultVersion);
        }
        catch (PackageBuildException ex)
        {
            stderr.WriteLine($"aos: build failed — {ex.Message}");
            return 1;
        }

        var target = outputPath ?? compiled.ModuleName + PackageLayout.FileExtension;
        File.WriteAllBytes(target, package.Bytes);
        stderr.WriteLine($"aos: wrote {target}: {package.Manifest.Name} {package.Manifest.Version}, package {package.Identity}");
        return 0;
    }

    private static int RunTest(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (!TryReadSourceFile(args, stderr, out var path, out var source))
            return path is null ? 2 : 3;

        var directory = Path.GetDirectoryName(Path.GetFullPath(path!)) ?? ".";
        var (diagnostics, results) = TestSource(source!, directory);
        PrintDiagnostics(diagnostics, path!, stderr);
        if (diagnostics.HasErrors)
        {
            stderr.WriteLine("aos: cannot run tests — fix the errors above");
            return 1;
        }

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
        string? offeringsPath = null;
        string? input = null;
        string? inputFilePath = null;
        string? recordingPath = null;
        var offeringRecordings = new Dictionary<string, string>(StringComparer.Ordinal);
        string? qualityPath = null;
        string? providersPath = null;
        string? sandboxPath = null;
        string? turnsPath = null;
        string? toolsPath = null;
        string? execution = null;
        var local = false;
        var profileOfferings = new Dictionary<(string Agent, string Profile), string>();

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
                case "--offerings":
                    if (!TakeValue(args, ref i, out offeringsPath))
                    {
                        stderr.WriteLine("aos: --offerings needs a path");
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
                case "--input-file":
                    if (!TakeValue(args, ref i, out inputFilePath))
                    {
                        stderr.WriteLine("aos: --input-file needs a path");
                        return 2;
                    }
                    break;
                case "--recording":
                    if (!TakeValue(args, ref i, out var recorded) || recorded is null)
                    {
                        stderr.WriteLine("aos: --recording needs a path");
                        return 2;
                    }

                    // 'offering=path' answers one offering, such as a gate's judge; a bare path answers every other call.
                    if (recorded.IndexOf('=', StringComparison.Ordinal) is var equals and > 0 && !recorded[..equals].Contains('\\') && !recorded[..equals].Contains('/'))
                    {
                        offeringRecordings[recorded[..equals]] = recorded[(equals + 1)..];
                    }
                    else
                    {
                        recordingPath = recorded;
                    }

                    break;
                case "--quality":
                    if (!TakeValue(args, ref i, out qualityPath))
                    {
                        stderr.WriteLine("aos: --quality needs a path");
                        return 2;
                    }
                    break;
                case "--turns":
                    if (!TakeValue(args, ref i, out turnsPath))
                    {
                        stderr.WriteLine("aos: --turns needs a path");
                        return 2;
                    }
                    break;
                case "--tools":
                    if (!TakeValue(args, ref i, out toolsPath))
                    {
                        stderr.WriteLine("aos: --tools needs a path");
                        return 2;
                    }
                    break;
                case "--sandbox":
                    if (!TakeValue(args, ref i, out sandboxPath))
                    {
                        stderr.WriteLine("aos: --sandbox needs a path");
                        return 2;
                    }
                    break;
                case "--providers":
                    if (!TakeValue(args, ref i, out providersPath))
                    {
                        stderr.WriteLine("aos: --providers needs a path");
                        return 2;
                    }
                    break;
                case "--profile-offering":
                    if (!TakeValue(args, ref i, out var mapping) || mapping?.Split('.', '=') is not [var agent, var profile, var mapped]
                        || agent.Length == 0 || profile.Length == 0 || mapped.Length == 0)
                    {
                        stderr.WriteLine("aos: --profile-offering needs Agent.profile=<offering id>");
                        return 2;
                    }
                    profileOfferings[(agent, profile)] = mapped;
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
        if (input is not null && inputFilePath is not null)
        {
            stderr.WriteLine("aos: give either --input or --input-file, not both");
            return 2;
        }
        if (file is null || (offering is null) == (offeringsPath is null) || (input is null && inputFilePath is null) || ModelSourceCount(recordingPath ?? (offeringRecordings.Count > 0 ? "" : null), turnsPath, providersPath) != 1)
        {
            stderr.WriteLine("aos: run --local needs a file, --input or --input-file, either --offering or --offerings, and exactly one of --recording, --turns or --providers");
            return 2;
        }
        if (inputFilePath is not null)
        {
            if (!InputFileReader.TryRead(inputFilePath, stderr, out var fileInput, out var inputExit))
            {
                return inputExit;
            }
            input = fileInput;
        }
        else if (input is null)
        {
            return 2;
        }
        if (!File.Exists(file))
        {
            stderr.WriteLine($"aos: file not found: {file}");
            return 3;
        }
        var modelSource = recordingPath ?? turnsPath ?? providersPath ?? offeringRecordings.Values.First();
        if (toolsPath is not null && !File.Exists(toolsPath))
        {
            stderr.WriteLine($"aos: file not found: {toolsPath}");
            return 3;
        }
        if (sandboxPath is not null && !File.Exists(sandboxPath))
        {
            stderr.WriteLine($"aos: file not found: {sandboxPath}");
            return 3;
        }
        if (!File.Exists(modelSource))
        {
            stderr.WriteLine($"aos: file not found: {modelSource}");
            return 3;
        }

        OfferingCatalog? catalog = null;
        if (offeringsPath is not null)
        {
            if (profileOfferings.Count > 0)
            {
                stderr.WriteLine("aos: --profile-offering applies to a pinned --offering; with --offerings each profile's own requirements choose");
                return 2;
            }

            if (!File.Exists(offeringsPath))
            {
                stderr.WriteLine($"aos: file not found: {offeringsPath}");
                return 3;
            }

            try
            {
                catalog = OfferingCatalog.Parse(await File.ReadAllTextAsync(offeringsPath, cancellationToken).ConfigureAwait(false));
            }
            catch (OfferingCatalogException ex)
            {
                stderr.WriteLine($"aos: {offeringsPath}: {ex.Message}");
                return 2;
            }
        }

        var usable = catalog is null
            ? profileOfferings.Values.Prepend(offering!).ToList()
            : catalog.Offerings.Select(entry => entry.Id).ToList();

        IReadOnlyDictionary<string, ProviderConnection>? connections = null;
        if (providersPath is not null)
        {
            try
            {
                connections = ProviderConnections.Parse(
                    await File.ReadAllTextAsync(providersPath, cancellationToken).ConfigureAwait(false), Environment.GetEnvironmentVariable);
            }
            catch (ProviderConfigurationException ex)
            {
                stderr.WriteLine($"aos: {providersPath}: {ex.Message}");
                return 2;
            }

            foreach (var id in usable)
            {
                if (!connections.ContainsKey(id))
                {
                    stderr.WriteLine($"aos: {providersPath} has no connection for offering '{id}'");
                    return 2;
                }
            }
        }

        var host = new Principal(new PrincipalId("aos-local"), CommandOrigin.System);
        QualitySetup? quality = null;
        if (qualityPath is not null)
        {
            try
            {
                quality = await QualitySetup.ReadAsync(qualityPath, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is QualitySetupException or IOException or UnauthorizedAccessException)
            {
                stderr.WriteLine($"aos: {qualityPath}: {ex.Message}");
                return 2;
            }
        }

        DeploymentCompilation compilation;
        if (file.EndsWith(PackageLayout.FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            // A package is checked before anything in it is trusted, then run from its CSM, never from its sources (ADR-0045).
            ApplicationPackage package;
            try
            {
                await using var stream = File.OpenRead(file);
                package = ApplicationPackage.Open(stream);
            }
            catch (PackageRefusedException ex)
            {
                stderr.WriteLine($"aos: {file}: package refused — {ex.Message}");
                return 1;
            }

            stderr.WriteLine($"aos: running {package.Manifest.Name} {package.Manifest.Version}, package {package.Identity}");
            compilation = Deployment.FromCompiled(package.Module, new TenantId("local"), host, callers: [], quality);
        }
        else
        {
            compilation = Deployment.Compile(File.ReadAllText(file), new TenantId("local"), host, callers: [], quality);
        }

        if (compilation.Diagnostics.Diagnostics.Count > 0)
        {
            PrintDiagnostics(compilation.Diagnostics, file, stderr);
        }
        if (compilation.Deployment is not { } deployment)
        {
            stderr.WriteLine($"aos: run failed — {compilation.Error}");
            return 1;
        }
        foreach (var warning in deployment.Warnings)
        {
            stderr.WriteLine($"aos: warning: {warning}");
        }

        var switches = deployment.Reactions
            .SelectMany(reaction => reaction.Statements)
            .Select(statement => statement.Action)
            .OfType<AgentOS.EventFabric.SwitchProfileAction>()
            .Distinct()
            .ToArray();
        foreach (var change in switches.Where(change => catalog is null && !profileOfferings.ContainsKey((change.Agent, change.Profile))))
        {
            stderr.WriteLine($"aos: warning: profile '{change.Profile}' of agent '{change.Agent}' has no --profile-offering, so a switch to it keeps offering '{offering}'");
        }

        if (sandboxPath is null && deployment.Commands.Count > 0)
        {
            stderr.WriteLine("aos: warning: the application declares commands, and without --sandbox none is offered and none runs");
        }

        ToolCatalog? tools = null;
        IReadOnlyDictionary<string, IEnumerable<TurnResponse>>? turns = null;
        try
        {
            if (toolsPath is not null)
            {
                tools = ToolFiles.ParseTools(await File.ReadAllTextAsync(toolsPath, cancellationToken).ConfigureAwait(false), Environment.GetEnvironmentVariable);
            }

            if (turnsPath is not null)
            {
                turns = ToolFiles.ParseTurns(await File.ReadAllTextAsync(turnsPath, cancellationToken).ConfigureAwait(false));
            }
        }
        catch (ToolFileException ex)
        {
            stderr.WriteLine($"aos: {ex.Message}");
            return 2;
        }

        using var http = connections is null ? null : OpenAiCompatibleInferenceGateway.CreateHttpClient();
        IInferenceGateway gateway = connections is not null
            ? RoutedInferenceGateway.ForConnections(connections, http!)
            : turns is not null
                ? new ScriptedTurnGateway(turns)
                : new RecordedInferenceGateway(await RecordingsAsync(recordingPath, offeringRecordings, usable, cancellationToken).ConfigureAwait(false));

        var ownsStore = store is null;
        store ??= await OpenStoreAsync(stderr, cancellationToken).ConfigureAwait(false);
        if (store is null)
        {
            return 1;
        }

        try
        {
            ICommandSandbox? sandbox = null;
            if (sandboxPath is not null && deployment.Commands.Count > 0)
            {
                sandbox = await ContainerSandbox.StartAsync(
                    SandboxSettings.Parse(await File.ReadAllTextAsync(sandboxPath, cancellationToken).ConfigureAwait(false)),
                    Path.GetDirectoryName(Path.GetFullPath(file))!, line => stderr.WriteLine("aos: sandbox: " + line), cancellationToken).ConfigureAwait(false);
            }

            var selection = catalog is null ? null : new ModelSelection(catalog, deployment.Models!);
            return await RunAgainstStoreAsync(store, deployment, offering ?? "", profileOfferings, selection, input, gateway, tools, sandbox, execution, stdout, stderr, cancellationToken).ConfigureAwait(false);
        }
        catch (SandboxException ex)
        {
            stderr.WriteLine($"aos: sandbox: {ex.Message}");
            return 1;
        }
        finally
        {
            if (ownsStore && store is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// <c>aos offerings pull</c>: writes the offerings file that <c>--offerings</c> and <c>--providers</c> read, from one
    /// source (ADR-0038). ModelLattice is the default; <c>--source file</c> checks a hand-written offerings file.
    /// </summary>
    private static async Task<int> PullOfferingsAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        const string usage = "aos: usage: aos offerings pull [--source modellattice|file] [--from <https ModelLattice url>] --select <file> --out <file>";
        if (args is not ["pull", .. var rest] || rest.Length % 2 != 0)
        {
            stderr.WriteLine(usage);
            return 2;
        }

        var flags = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < rest.Length; i += 2)
        {
            if (rest[i] is not ("--source" or "--from" or "--select" or "--out") || !flags.TryAdd(rest[i], rest[i + 1]))
            {
                stderr.WriteLine(usage);
                return 2;
            }
        }

        if (!flags.TryGetValue("--select", out var select) || !flags.TryGetValue("--out", out var output))
        {
            stderr.WriteLine(usage);
            return 2;
        }

        using var http = new HttpClient();
        IOfferingSource source;
        switch (flags.GetValueOrDefault("--source", "modellattice"))
        {
            case "modellattice":
                if (!flags.TryGetValue("--from", out var from) || !Uri.TryCreate(from, UriKind.Absolute, out var url)
                    || (url.Scheme != Uri.UriSchemeHttps && !(url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)))
                {
                    stderr.WriteLine(usage);
                    return 2;
                }

                source = new ModelLatticeSource(http, url);
                break;
            case "file" when !flags.ContainsKey("--from"):
                source = new FileOfferingSource();
                break;
            default:
                stderr.WriteLine(usage);
                return 2;
        }

        if (!File.Exists(select))
        {
            stderr.WriteLine($"aos: file not found: {select}");
            return 3;
        }

        try
        {
            var snapshot = await source.SnapshotAsync(await File.ReadAllTextAsync(select, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            foreach (var reason in snapshot.Skipped)
            {
                stderr.WriteLine($"aos: warning: {reason}");
            }

            await File.WriteAllTextAsync(output, snapshot.Json, cancellationToken).ConfigureAwait(false);
            stdout.WriteLine($"wrote {snapshot.Offerings} offerings from {source.Name} to {output}");
            return 0;
        }
        catch (OfferingCatalogException ex)
        {
            stderr.WriteLine($"aos: {ex.Message}");
            return 1;
        }
    }

    /// <summary>How many model sources a run was given: exactly one of recording, turns or providers.</summary>
    private static int ModelSourceCount(string? recording, string? turns, string? providers) =>
        (recording is null ? 0 : 1) + (turns is null ? 0 : 1) + (providers is null ? 0 : 1);

    /// <summary>
    /// Every offering a recorded run may use answers with the same recording, except an offering given its own, such as a
    /// gate's judge.
    /// </summary>
    private static async Task<Dictionary<string, string>> RecordingsAsync(
        string? path, IReadOnlyDictionary<string, string> byOffering, IEnumerable<string> offerings, CancellationToken cancellationToken)
    {
        var recordings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (path is not null)
        {
            var recording = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            foreach (var id in offerings.Distinct(StringComparer.Ordinal))
            {
                recordings[id] = recording;
            }
        }

        foreach (var (id, file) in byOffering)
        {
            recordings[id] = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
        }

        return recordings;
    }

    /// <summary>Deletes a finished execution's workspaces. The work is done, so trouble here is told and does not fail the run.</summary>
    private static async Task CloseSandboxAsync(ICommandSandbox sandbox, SandboxScope scope, TextWriter stderr, CancellationToken cancellationToken)
    {
        try
        {
            await sandbox.CloseAsync(scope, cancellationToken).ConfigureAwait(false);
        }
        catch (SandboxException ex)
        {
            stderr.WriteLine($"aos: warning: the execution's workspace was not deleted: {ex.Message}");
        }
    }

    private static async Task<int> RunAgainstStoreAsync(
        IExecutionStore store,
        Deployment deployment,
        string offering,
        IReadOnlyDictionary<(string Agent, string Profile), string> profileOfferings,
        ModelSelection? selection,
        string input,
        IInferenceGateway gateway,
        ToolCatalog? tools,
        ICommandSandbox? sandbox,
        string? execution,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        var pipeline = new AdmissionPipeline(store, deployment.Catalog);
        var executionId = new ExecutionId(string.IsNullOrWhiteSpace(execution) ? Guid.NewGuid().ToString("n") : execution);
        var scope = new SandboxScope(deployment.Tenant.Value, executionId.Value);
        if (sandbox is not null && await store.FindExecutionAsync(executionId, cancellationToken).ConfigureAwait(false) is null)
        {
            // The copy is made as the execution starts (ADR-0058, decision 2), so what changes in the folder later does not reach it.
            foreach (var workspace in deployment.PlanWith(offering).SelectMany(item => item.Commands ?? []).Select(command => command.Workspace).DistinctBy(workspace => workspace.Name))
            {
                await sandbox.OpenAsync(scope, workspace, cancellationToken).ConfigureAwait(false);
            }
        }

        var result = await new LocalWorkRunner(pipeline, gateway, tools: tools, sandbox: sandbox).RunPlanAsync(
            deployment.Tenant,
            deployment.Host,
            executionId,
            new CorrelationId(executionId.Value),
            deployment.PlanWith(offering, profileOfferings: profileOfferings, offerings: selection?.Catalog),
            input,
            cancellationToken: cancellationToken,
            thresholdSwitches: deployment.ThresholdSwitches,
            spaces: deployment.Spaces,
            selection: selection,
            reactions: deployment.Reactions,
            wallTime: deployment.WallTime,
            outcome: deployment.OutcomeWith(offerings: selection?.Catalog)).ConfigureAwait(false);

        var state = result.State;
        if (sandbox is not null
            && (store is InMemoryExecutionStore || await store.FindExecutionAsync(executionId, cancellationToken).ConfigureAwait(false) is not { } kept || kept.Phase.IsTerminal()))
        {
            // Nothing can read a workspace after its execution until patches are built, and an execution that is not stored cannot be resumed.
            await CloseSandboxAsync(sandbox, scope, stderr, cancellationToken).ConfigureAwait(false);
        }

        if (!result.Completed || state is null)
        {
            var waits = result.QuestionPending || result.ApprovalPending;
            // Many failures carry no state, so the store is asked. The reason comes last, where it is seen after long work.
            state = await store.FindExecutionAsync(executionId, cancellationToken).ConfigureAwait(false) ?? state;
            if (state is not null && state.Tenant == deployment.Tenant)
            {
                RunProgress.Write(state, await store.ExecutionEventsAsync(executionId, cancellationToken: cancellationToken).ConfigureAwait(false), deployment.Results, stderr, waits);
            }

            if (waits)
            {
                stderr.WriteLine($"aos: waiting for a person — {result.Failure}");
                stderr.WriteLine(store is InMemoryExecutionStore
                    ? "aos: this run is not stored, so it cannot go on. Set AGENTOS_POSTGRES to keep a run that waits"
                    : $"aos: after the decision, run the same command with --execution {executionId.Value} to go on");
                return 1;
            }

            stderr.WriteLine($"aos: run failed — {result.Failure}");
            if (state?.Phase == ExecutionPhase.Failed)
            {
                stderr.WriteLine($"aos: execution {executionId.Value} failed and cannot be resumed");
            }

            return 1;
        }

        stdout.WriteLine($"execution {executionId.Value}");
        foreach (var item in deployment.Plan)
        {
            var artifact = state.Artifacts.FirstOrDefault(a => a.WorkItemName == item.WorkItemName);
            if (artifact is null)
            {
                stderr.WriteLine($"aos: run failed — {item.WorkItemName} did not publish an artifact");
                return 1;
            }

            stdout.WriteLine($"work {item.WorkItemName} by {item.Assignee}");
            stdout.WriteLine($"offering {artifact.OfferingId}");
            stdout.WriteLine(ReadableText(artifact, deployment.Results));
        }
        var events = await store.ExecutionEventsAsync(executionId, cancellationToken: cancellationToken).ConfigureAwait(false);
        CallTimes.Write(events, stderr);
        foreach (var happened in events)
        {
            stdout.WriteLine($"event {happened.Sequence} {happened.Type}");
        }

        OutcomeLines.Write(state, stdout);
        return 0;
    }

    /// <summary>A published result for a person: one that is JSON is laid out as text.</summary>
    internal static string ReadableText(PublishedArtifact artifact, IReadOnlyDictionary<string, DeclaredResult> results) =>
        artifact.Format == ArtifactFormats.Json && results.TryGetValue(artifact.WorkItemName, out var type) ? type.ReadableText(artifact.Content) : artifact.Content;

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

        var (diagnostics, formatted) = FormatSource(source!);
        if (diagnostics.HasErrors)
        {
            PrintDiagnostics(diagnostics, path!, stderr);
            stderr.WriteLine("aos: cannot format a file that does not parse");
            return 1;
        }

        if (outputPath is null) stdout.Write(formatted);
        else
        {
            File.WriteAllText(outputPath, formatted!);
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

    internal static (DiagnosticBag Diagnostics, ModuleFile Module, Binder Binder) CheckSource(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        var checker = new Checker(module, diagnostics);
        checker.Check();
        return (diagnostics, module, checker.Binder);
    }

    internal static (DiagnosticBag Diagnostics, string? Formatted) FormatSource(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = Parser.Parse(source, diagnostics);
        return (diagnostics, diagnostics.HasErrors ? null : ModulePrinter.Print(module));
    }

    internal static (DiagnosticBag Diagnostics, IReadOnlyList<TestResult> Results) TestSource(
        string source, string sourceDirectory, Func<string, string>? resolveFixturePath = null)
    {
        var (diagnostics, module, _) = CheckSource(source);
        return (diagnostics, diagnostics.HasErrors ? [] : TestRunner.Run(module, sourceDirectory, resolveFixturePath));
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

    internal static string VersionString()
    {
        var assembly = typeof(Cli).Assembly;
        var informational = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(assembly)
            ?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            return plus > 0 ? informational[..plus] : informational;
        }

        return assembly.GetName().Version?.ToString() ?? "0.0.0-dev";
    }
}
