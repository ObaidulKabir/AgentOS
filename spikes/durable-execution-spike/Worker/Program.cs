// Durable-execution fault-injection spike worker (ADR-0036).
//
// Simulates one agent assignment as a sequence of steps, each with one "expensive external
// effect" (think: a model call). Every journal write is committed on its own, before moving
// on, exactly as ADR-0014 §8.3 requires. On (re)start it resumes from whatever the journal
// already shows instead of re-running anything that was already recorded — the property that
// makes recovery cheap and correct.
//
// Env vars:
//   AGENTOS_SPIKE_CONN        PostgreSQL connection string (required)
//   AGENTOS_SPIKE_EXECUTION   execution id (required)
//   AGENTOS_SPIKE_STEPS       total step count (default 3)
//   AGENTOS_SPIKE_CRASH_AT    "<stepNo>:<boundary>" to inject a hard crash at that exact point.
//                             boundary is one of: after_intent, after_external_call, after_outcome, after_all_steps
using Npgsql;

var connString = RequireEnv("AGENTOS_SPIKE_CONN");
var executionId = RequireEnv("AGENTOS_SPIKE_EXECUTION");
var totalSteps = int.Parse(Environment.GetEnvironmentVariable("AGENTOS_SPIKE_STEPS") ?? "3");
var crashAt = ParseCrashAt(Environment.GetEnvironmentVariable("AGENTOS_SPIKE_CRASH_AT"));

await using var conn = new NpgsqlConnection(connString);
await conn.OpenAsync();

await EnsureExecutionRow(conn, executionId);

for (int step = 1; step <= totalSteps; step++)
{
    var existingOutcome = await ReadOutcome(conn, executionId, step);
    if (existingOutcome is not null)
    {
        Console.WriteLine($"[worker] step {step}: outcome already journaled ('{existingOutcome}') — reusing, no external call.");
        continue;
    }

    var intent = $"call-model(step={step})";
    await WriteIntent(conn, executionId, step, intent);
    Console.WriteLine($"[worker] step {step}: intent journaled.");
    MaybeCrash(step, "after_intent");

    // The "expensive external effect": every real invocation leaves a row here.
    // If recovery is correct, this executes AT MOST ONCE per (execution, step) ever.
    var result = await PerformExternalCallAndRecord(conn, executionId, step);
    Console.WriteLine($"[worker] step {step}: external call performed, result={result}.");
    MaybeCrash(step, "after_external_call");

    await WriteOutcome(conn, executionId, step, result);
    Console.WriteLine($"[worker] step {step}: outcome journaled.");
    MaybeCrash(step, "after_outcome");
}

MaybeCrash(0, "after_all_steps"); // step 0 = "applies regardless of which step we're on"

var finalState = await FinalizeExecution(conn, executionId, totalSteps);
Console.WriteLine($"[worker] ALL DONE. final_state={finalState}");
return 0;

static string RequireEnv(string name) =>
    Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"{name} is required");

static (int step, string boundary)? ParseCrashAt(string? spec)
{
    if (string.IsNullOrEmpty(spec)) return null;
    var parts = spec.Split(':', 2);
    return (int.Parse(parts[0]), parts[1]);
}

void MaybeCrash(int step, string boundary)
{
    if (crashAt is { } c && c.step == step && c.boundary == boundary)
    {
        Console.Out.Flush();
        Console.WriteLine($"[worker] INJECTED CRASH at step={step} boundary={boundary}");
        Console.Out.Flush();
        Environment.FailFast("injected crash for fault-injection spike");
    }
}

static async Task EnsureExecutionRow(NpgsqlConnection conn, string executionId)
{
    await using var cmd = new NpgsqlCommand(
        "insert into spike_executions (execution_id, status) values ($1, 'Running') on conflict (execution_id) do nothing",
        conn);
    cmd.Parameters.AddWithValue(executionId);
    await cmd.ExecuteNonQueryAsync();
}

static async Task<string?> ReadOutcome(NpgsqlConnection conn, string executionId, int step)
{
    await using var cmd = new NpgsqlCommand(
        "select outcome from spike_steps where execution_id = $1 and step_no = $2", conn);
    cmd.Parameters.AddWithValue(executionId);
    cmd.Parameters.AddWithValue(step);
    var result = await cmd.ExecuteScalarAsync();
    return result as string;
}

static async Task WriteIntent(NpgsqlConnection conn, string executionId, int step, string intent)
{
    await using var cmd = new NpgsqlCommand(
        """
        insert into spike_steps (execution_id, step_no, intent, intent_at)
        values ($1, $2, $3, now())
        on conflict (execution_id, step_no) do update set intent = excluded.intent, intent_at = excluded.intent_at
        """, conn);
    cmd.Parameters.AddWithValue(executionId);
    cmd.Parameters.AddWithValue(step);
    cmd.Parameters.AddWithValue(intent);
    await cmd.ExecuteNonQueryAsync();
}

static async Task<string> PerformExternalCallAndRecord(NpgsqlConnection conn, string executionId, int step)
{
    // Models a provider/tool invoked with an idempotency key of (executionId, step):
    // a crash can land here before the outcome is journaled, so a resumed worker may
    // call this again for the same step. The unique constraint means a true duplicate
    // call never happens — the "resend" instead reads back the first attempt's own
    // result, exactly as ADR-0014 §10.3/§10.4 requires for idempotent writes.
    await using var insert = new NpgsqlCommand(
        """
        insert into spike_external_calls (execution_id, step_no) values ($1, $2)
        on conflict (execution_id, step_no) do nothing
        returning id
        """, conn);
    insert.Parameters.AddWithValue(executionId);
    insert.Parameters.AddWithValue(step);
    var inserted = await insert.ExecuteScalarAsync();
    if (inserted is long newId)
        return $"result-of-call-{newId}";

    await using var select = new NpgsqlCommand(
        "select id from spike_external_calls where execution_id = $1 and step_no = $2", conn);
    select.Parameters.AddWithValue(executionId);
    select.Parameters.AddWithValue(step);
    var existingId = (long)(await select.ExecuteScalarAsync())!;
    Console.WriteLine($"[worker] step {step}: external call already recorded as id={existingId} — resend returned the same result instead of a new call.");
    return $"result-of-call-{existingId}";
}

static async Task WriteOutcome(NpgsqlConnection conn, string executionId, int step, string outcome)
{
    await using var cmd = new NpgsqlCommand(
        "update spike_steps set outcome = $1, outcome_at = now() where execution_id = $2 and step_no = $3",
        conn);
    cmd.Parameters.AddWithValue(outcome);
    cmd.Parameters.AddWithValue(executionId);
    cmd.Parameters.AddWithValue(step);
    await cmd.ExecuteNonQueryAsync();
}

static async Task<string> FinalizeExecution(NpgsqlConnection conn, string executionId, int totalSteps)
{
    // Idempotent command application: a duplicate finalize (same key) must not
    // run the effect twice or change the row a second time (ADR-0003 / ADR-0014).
    var idempotencyKey = $"finalize:{executionId}";
    await using (var check = new NpgsqlCommand(
        "insert into spike_commands (idempotency_key) values ($1) on conflict do nothing returning idempotency_key",
        conn))
    {
        check.Parameters.AddWithValue(idempotencyKey);
        var inserted = await check.ExecuteScalarAsync();
        if (inserted is null)
        {
            Console.WriteLine("[worker] finalize command already applied — skipping (idempotent).");
            await using var read = new NpgsqlCommand(
                "select final_state from spike_executions where execution_id = $1", conn);
            read.Parameters.AddWithValue(executionId);
            return (string)(await read.ExecuteScalarAsync())!;
        }
    }

    await using var outcomes = new NpgsqlCommand(
        "select outcome from spike_steps where execution_id = $1 order by step_no", conn);
    outcomes.Parameters.AddWithValue(executionId);
    var parts = new List<string>();
    await using (var reader = await outcomes.ExecuteReaderAsync())
        while (await reader.ReadAsync())
            parts.Add(reader.GetString(0));

    var finalState = string.Join(" | ", parts);
    await using var update = new NpgsqlCommand(
        "update spike_executions set status = 'Completed', final_state = $1 where execution_id = $2", conn);
    update.Parameters.AddWithValue(finalState);
    update.Parameters.AddWithValue(executionId);
    await update.ExecuteNonQueryAsync();
    return finalState;
}
