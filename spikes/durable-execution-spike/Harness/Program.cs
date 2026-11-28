// Fault-injection harness for the ADR-0036 durable-execution spike.
//
// For every defined journal boundary and step, this: (1) runs the worker with an injected
// hard crash at that exact point, (2) confirms it actually crashed, (3) re-runs the worker
// normally to let it resume, (4) checks that the simulated expensive external effect fired
// exactly once per step across the whole crash-and-resume cycle — never zero, never twice —
// and that the finalize command is idempotent on a redundant re-run.
//
// Each scenario's expected call ids are NOT compared against the baseline run's literal
// string: spike_external_calls.id is one bigserial shared across every execution_id this
// process touches, so each scenario's own ids are naturally offset from the baseline's.
// What must hold, independent of the shared sequence, is checked structurally instead:
// exactly TotalSteps external calls and TotalSteps distinct, non-empty result segments.
using System.Diagnostics;
using Npgsql;

const string ConnString = "Host=localhost;Port=55432;Username=postgres;Password=agentos;Database=agentos_spike";
const int TotalSteps = 3;

var workerDll = ResolveWorkerDll();
await using var adminConn = new NpgsqlConnection(ConnString);
await adminConn.OpenAsync();
await ApplySchema(adminConn);

Console.WriteLine("=== Baseline run (no faults) ===");
var baselineExec = "baseline";
await ResetExecution(adminConn, baselineExec);
RunWorker(workerDll, ConnString, baselineExec, TotalSteps, crashAt: null);
var baselineState = await ReadFinalState(adminConn, baselineExec);
var baselineCalls = await CountExternalCalls(adminConn, baselineExec);
Console.WriteLine($"baseline final_state = '{baselineState}', external calls = {baselineCalls} (expected {TotalSteps}) — sanity check only, not a cross-run oracle.");

if (baselineState is null || baselineCalls != TotalSteps || baselineState.Split(" | ", StringSplitOptions.None).Length != TotalSteps)
{
    Console.WriteLine("BASELINE ITSELF FAILED — aborting fault-injection scenarios.");
    return 1;
}

var boundaries = new[] { "after_intent", "after_external_call", "after_outcome" };
var scenarios = new List<(int step, string boundary)>();
foreach (var b in boundaries)
    for (int s = 1; s <= TotalSteps; s++)
        scenarios.Add((s, b));
scenarios.Add((0, "after_all_steps"));

var results = new List<(string label, bool pass, string detail)>();

foreach (var (step, boundary) in scenarios)
{
    var label = $"step={step} boundary={boundary}";
    var execId = $"fault-{step}-{boundary}-{Guid.NewGuid():N}".Substring(0, 40);
    Console.WriteLine();
    Console.WriteLine($"=== Scenario: {label} (execution {execId}) ===");
    await ResetExecution(adminConn, execId);

    var crashed = RunWorker(workerDll, ConnString, execId, TotalSteps, crashAt: $"{step}:{boundary}");
    if (crashed == 0)
    {
        results.Add((label, false, "worker exited 0 (clean) — crash injection did not actually interrupt it"));
        continue;
    }
    Console.WriteLine($"  worker crashed as expected (exit code {crashed}). Resuming...");

    var resumeExit = RunWorker(workerDll, ConnString, execId, TotalSteps, crashAt: null);
    if (resumeExit != 0)
    {
        results.Add((label, false, $"resume run itself failed to complete (exit {resumeExit})"));
        continue;
    }

    var finalState = await ReadFinalState(adminConn, execId);
    var callCount = await CountExternalCalls(adminConn, execId);

    var problems = new List<string>();
    var segments = finalState?.Split(" | ", StringSplitOptions.None) ?? [];
    if (segments.Length != TotalSteps)
        problems.Add($"final_state has {segments.Length} segments, expected {TotalSteps}: '{finalState}'");
    else if (segments.Distinct().Count() != TotalSteps)
        problems.Add($"final_state segments are not all distinct (a step's result was duplicated into another step's slot): '{finalState}'");
    if (callCount != TotalSteps)
        problems.Add($"external call count {callCount}, expected exactly {TotalSteps} (no duplicate, no missing)");

    // Idempotency re-check: finalize again and make sure nothing changes / nothing double-applies.
    var commandRowsBefore = await CountCommandRows(adminConn, $"finalize:{execId}");
    RunWorker(workerDll, ConnString, execId, TotalSteps, crashAt: null); // should be a no-op resume + idempotent finalize
    var commandRowsAfter = await CountCommandRows(adminConn, $"finalize:{execId}");
    var callCountAfter = await CountExternalCalls(adminConn, execId);
    if (commandRowsBefore != 1 || commandRowsAfter != 1)
        problems.Add($"idempotency_key row count not stable at 1 (before={commandRowsBefore}, after={commandRowsAfter})");
    if (callCountAfter != TotalSteps)
        problems.Add($"external call count changed after a redundant re-run: {callCountAfter}, expected {TotalSteps}");

    if (problems.Count == 0)
        results.Add((label, true, $"{TotalSteps} distinct result segments, exactly {callCount} external calls, idempotent on redundant re-run"));
    else
        results.Add((label, false, string.Join("; ", problems)));
}

Console.WriteLine();
Console.WriteLine("=== SUMMARY ===");
var report = new List<string>
{
    "# Durable-execution fault-injection spike — results",
    "",
    $"Run at: {DateTime.UtcNow:O}",
    $"Baseline: final_state='{baselineState}', external calls={baselineCalls}",
    "",
    "| Scenario | Pass | Detail |",
    "|---|---|---|",
};
int passCount = 0;
foreach (var (label, pass, detail) in results)
{
    Console.WriteLine($"[{(pass ? "PASS" : "FAIL")}] {label}: {detail}");
    report.Add($"| {label} | {(pass ? "✅" : "❌")} | {detail.Replace("|", "\\|")} |");
    if (pass) passCount++;
}
Console.WriteLine($"{passCount}/{results.Count} scenarios passed.");
report.Add("");
report.Add($"**{passCount}/{results.Count} scenarios passed.**");
File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "REPORT.md"), report);

return passCount == results.Count ? 0 : 1;

static string ResolveWorkerDll()
{
    var configuration = "Release";
    var candidate = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Worker", "bin", configuration, "net10.0", "AgentOS.Spikes.Durable.Worker.dll"));
    if (!File.Exists(candidate))
        throw new FileNotFoundException($"Worker not built. Run: dotnet build -c {configuration} ../Worker", candidate);
    return candidate;
}

static int RunWorker(string workerDll, string connString, string executionId, int steps, string? crashAt)
{
    var psi = new ProcessStartInfo("dotnet", $"\"{workerDll}\"")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    psi.EnvironmentVariables["AGENTOS_SPIKE_CONN"] = connString;
    psi.EnvironmentVariables["AGENTOS_SPIKE_EXECUTION"] = executionId;
    psi.EnvironmentVariables["AGENTOS_SPIKE_STEPS"] = steps.ToString();
    if (crashAt is not null)
        psi.EnvironmentVariables["AGENTOS_SPIKE_CRASH_AT"] = crashAt;
    // Environment.FailFast writes a full crash report to stderr. Both streams must be
    // drained concurrently (event-driven, not ReadToEnd-then-WaitForExit) or a large
    // stderr write fills its OS pipe buffer, blocks the child, and deadlocks this harness.
    using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
    process.OutputDataReceived += (_, e) => { if (e.Data is { } l) Console.WriteLine("    " + l); };
    process.ErrorDataReceived += (_, e) => { if (e.Data is { } l) Console.WriteLine("    [stderr] " + l); };
    process.Start();
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    if (!process.WaitForExit(30_000))
    {
        Console.WriteLine("    (worker did not exit within 30s — killing it)");
        process.Kill(entireProcessTree: true);
        process.WaitForExit(5_000);
    }
    return process.ExitCode;
}

static async Task ApplySchema(NpgsqlConnection conn)
{
    var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "schema.sql"));
    await using var cmd = new NpgsqlCommand(sql, conn);
    await cmd.ExecuteNonQueryAsync();
}

static async Task ResetExecution(NpgsqlConnection conn, string executionId)
{
    foreach (var sql in new[]
             {
                 "delete from spike_external_calls where execution_id = $1",
                 "delete from spike_steps where execution_id = $1",
                 "delete from spike_commands where idempotency_key = 'finalize:' || $1",
                 "delete from spike_executions where execution_id = $1",
             })
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue(executionId);
        await cmd.ExecuteNonQueryAsync();
    }
}

static async Task<string?> ReadFinalState(NpgsqlConnection conn, string executionId)
{
    await using var cmd = new NpgsqlCommand("select final_state from spike_executions where execution_id = $1", conn);
    cmd.Parameters.AddWithValue(executionId);
    return (string?)await cmd.ExecuteScalarAsync();
}

static async Task<long> CountExternalCalls(NpgsqlConnection conn, string executionId)
{
    await using var cmd = new NpgsqlCommand("select count(*) from spike_external_calls where execution_id = $1", conn);
    cmd.Parameters.AddWithValue(executionId);
    return (long)(await cmd.ExecuteScalarAsync())!;
}

static async Task<long> CountCommandRows(NpgsqlConnection conn, string idempotencyKey)
{
    await using var cmd = new NpgsqlCommand("select count(*) from spike_commands where idempotency_key = $1", conn);
    cmd.Parameters.AddWithValue(idempotencyKey);
    return (long)(await cmd.ExecuteScalarAsync())!;
}
