-- Minimal step-journal prototype for the ADR-0036 fault-injection spike.
-- Each journal write below is its own committed statement (not batched into one
-- giant per-step transaction), matching ADR-0014 "journaled, durably, before moving on".

drop table if exists spike_external_calls;
drop table if exists spike_commands;
drop table if exists spike_steps;
drop table if exists spike_executions;

create table spike_executions (
  execution_id text primary key,
  status       text not null,          -- Running | Completed
  final_state  text
);

create table spike_steps (
  execution_id text not null references spike_executions(execution_id),
  step_no      int  not null,
  intent       text,                   -- recorded BEFORE the external call (ADR-0014 §8.3)
  intent_at    timestamptz,
  outcome      text,                   -- recorded AFTER the external call returns
  outcome_at   timestamptz,
  primary key (execution_id, step_no)
);

-- One row per *logical* command application. A second apply with the same key
-- must not add a second row and must not re-run the effect (idempotency, ADR-0003/0014).
create table spike_commands (
  idempotency_key text primary key,
  applied_at      timestamptz not null default now()
);

-- One row per *actual* invocation of the simulated expensive/paid external effect.
-- Correctness requires exactly one row per (execution_id, step_no) across an entire
-- run, including every crash-and-resume cycle a fault-injection scenario puts it through.
--
-- The unique constraint models a real provider/tool that is given an idempotency key
-- (ADR-0014 §10.3/§10.4: "writes with idempotency keys are re-issued with the same key").
-- A worker that crashed after this insert but before journaling the outcome must not
-- get a second row on resume — it must get the first attempt's own result back.
create table spike_external_calls (
  id           bigserial primary key,
  execution_id text not null,
  step_no      int  not null,
  called_at    timestamptz not null default now(),
  unique (execution_id, step_no)
);
