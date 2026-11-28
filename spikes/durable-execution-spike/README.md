# Durable-execution fault-injection spike (ADR-0036)

Validates the semantics ADR-0014 requires — journaled steps, idempotent effects, idempotent
commands, no blind retries — against a real PostgreSQL database and real process kills, before
that machinery is built for real in workstream W2/W3.

## Structure

- `schema.sql` — the toy step-journal schema.
- `Worker/` — simulates one agent assignment as a sequence of journaled steps. Can be told to
  hard-crash (`Environment.FailFast`, no cleanup) at an exact journal boundary via
  `AGENTOS_SPIKE_CRASH_AT=<step>:<boundary>`.
- `Harness/` — for every boundary and step, crashes the worker there, resumes it, and checks
  that the simulated expensive external effect ran exactly once per step and that finalization
  is idempotent on a redundant re-run. Writes `REPORT.md` next to `schema.sql`.
- `SPIKE-FINDINGS.md` — hand-written analysis of what the harness found, including one real bug
  it caught in the worker's first draft (see below).

## Running it

```powershell
docker compose -f ../../infra/docker-compose.spike.yml up -d
dotnet build Worker -c Release
dotnet build Harness -c Release
dotnet Harness/bin/Release/net10.0/AgentOS.Spikes.Durable.Harness.dll
docker compose -f ../../infra/docker-compose.spike.yml down
```

## What this did and didn't catch

The harness's first run found a genuine bug, not a harness artifact: crashing right after the
simulated external call but before its outcome was journaled caused the resumed worker to call
the external effect a second time. The fix was the one ADR-0014 already specifies — give the
call an idempotency key the receiver dedupes on — modeled here with a unique constraint on
`spike_external_calls (execution_id, step_no)`. See `SPIKE-FINDINGS.md` for the full account,
including a test-oracle bug of my own that showed up alongside the real one and had to be told
apart from it.

This is a toy model, not the real kernel: one process, one simulated effect, hand-picked crash
points. It demonstrates the *shape* of the problem and that PostgreSQL-backed journaling with
idempotent writes solves it, not that the real multi-node kernel (leases, fencing, the
transactional outbox) will behave identically — that needs the real fault-injection suite this
spike's harness is a sketch for (docs/delivery/mvp-build-plan.md, milestone M3).
