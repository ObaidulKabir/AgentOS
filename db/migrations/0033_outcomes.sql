-- The outcome an execution must produce, recorded when it starts, and the verdicts of its contract (ADR-0063).
-- A verdict names one version of the outcome's artifact by its hash. Executions started before this migration have no outcome.
-- Numbers 0031 and 0032 are taken by branches that are not merged yet.

alter table kernel.execution add column if not exists outcome_name text;
alter table kernel.execution add column if not exists outcome_work_item text;
alter table kernel.execution add column if not exists outcome_contract text;

create table if not exists kernel.outcome_verdict (
    execution_id text not null references kernel.execution (execution_id),
    ordinal integer not null,
    work_item_name text not null,
    version integer not null,
    content_hash text not null,
    contract text not null,
    outcome text not null,
    not_passed text not null,
    primary key (execution_id, ordinal)
);
