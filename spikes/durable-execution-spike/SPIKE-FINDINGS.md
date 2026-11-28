# Durable-execution fault-injection spike — findings and recommendation

| Field | Value |
|---|---|
| Spike for | [ADR-0036](../../docs/architecture/decisions/0036-durable-execution-built-on-kernel.md) |
| Date run | 2026-11-28 |
| Raw output | [REPORT.md](REPORT.md) (regenerate: see [README.md](README.md)) |
| Environment | .NET 10.0.404, Windows, Release build, PostgreSQL 17 in Docker |

## What was actually tested

A toy worker journals a 3-step agent assignment to real PostgreSQL, one simulated "expensive external effect" per step, exactly as ADR-0014 describes: intent recorded before the call, outcome recorded after. A harness forced a hard crash (`Environment.FailFast` — no finally blocks, no flush, the closest a single process can get to a real kill) at every meaningful journal boundary (`after_intent`, `after_external_call`, `after_outcome`, `after_all_steps`) at each step, then restarted the worker and checked that recovery was both correct and cheap: the external effect ran exactly once per step across the whole crash-and-resume cycle, and finalizing twice had no additional effect.

10 scenarios × first run (forced crash) + resume run + redundant re-run = 30 worker process launches against one database, all through real `Process.Start`/`Process.Kill` and real PostgreSQL commits, not simulated in-process.

## Results

**10/10 scenarios pass.** See [REPORT.md](REPORT.md) for the full table.

This is not the finding worth recording, though — a harness that silently got the first version "right" would have been the less useful outcome. What's worth recording is what went wrong on the way here and why.

## Two real problems the first run surfaced, and why they were different kinds of problem

The first full run reported **0/10 passed**, with every scenario flagged for a "final_state mismatch". Two genuinely different things were going on, and telling them apart mattered:

### 1. A bug in the harness's own test oracle (not a durability bug)

`spike_external_calls.id` is one `bigserial` shared across every `execution_id` the harness process touches in a run. The harness was comparing each scenario's final result string against the *literal* baseline string — but the baseline's call ids (1, 2, 3) and a later scenario's call ids (34, 35, 36, by the time ten scenarios had each made three calls) were never going to match, regardless of whether recovery was correct. This was a mistake in the test, not evidence of anything wrong in the worker.

**Fix:** stop comparing against a fixed baseline string across runs; check the property that's actually invariant regardless of the shared sequence — exactly `TotalSteps` distinct, non-empty result segments, and exactly `TotalSteps` external-call rows for that execution.

### 2. A real bug in the worker's recovery logic

Once the oracle was fixed, the `after_external_call` boundary specifically still failed: 4 external calls instead of 3, and the count kept growing on a redundant re-run too. This was real. The worker's recovery check was only "does this step already have a journaled *outcome*?" — and a crash between recording the external call and journaling its outcome meant the resumed worker saw no outcome yet and called the external effect a second time for the same step. That is precisely the failure ADR-0014 names and says must not happen: a write with an unknown outcome must never be blindly retried.

**Fix:** the one ADR-0014 already specifies — give the call an idempotency key the receiver dedupes on. Modeled here with a unique constraint on `spike_external_calls (execution_id, step_no)` and an upsert that returns the *first* attempt's result on a second try, rather than creating a second row. After this fix, a resumed worker that re-reaches this boundary gets back the same result it would have journaled the first time, and the external-call count stays exactly `TotalSteps` through every crash-and-resume cycle, including a deliberately redundant third run.

### Why distinguishing these mattered

Both symptoms looked identical at first ("final_state mismatch") until the call-count numbers were read carefully. Fixing only the oracle without separately checking the call counts would have hidden a real correctness bug behind a corrected but still-too-generous test. Fixing only the worker without also fixing the oracle would have left a test that could never actually pass, for reasons unrelated to correctness. Both had to be diagnosed and fixed as two separate things.

## Recommendation

This spike supports ADR-0036's decision (build on the kernel and PostgreSQL) rather than undermining it: the properties ADR-0014 asks for — intent-before-call journaling, idempotent external effects, idempotent command application, resumption that reuses recorded results instead of blindly repeating paid or side-effecting work — are achievable on plain PostgreSQL with ordinary SQL, no external workflow engine involved. The bug this spike caught is exactly the kind of thing the **real** fault-injection harness (ADR-0036's validation spike, milestone M3 in the build plan) needs to keep catching once the real kernel, leases, outbox and step journal exist — this toy version is evidence that the technique works, not a substitute for running it against the real thing.

## What remains before ADR-0036's validation spike is fully closed

- [ ] Run the same style of fault injection against the **real** kernel once W2/W3 build it (leases and fencing, the transactional outbox, the real step journal) — this toy worker has none of those; it only models the journal-and-resume shape.
- [ ] Add multi-process concurrent-writer scenarios (two kernel nodes racing for the same execution's lease) — this spike only ever ran one worker process at a time.
- [ ] Measure journal write latency under realistic concurrency, against the plan's p99 < 20 ms target — this spike measured correctness, not throughput.
