-- How many times a rejected outcome may be repaired, recorded when the execution starts, and the repairs the kernel admitted (ADR-0063).
-- Each repair is one added work item with the origin remediation. An execution started before this migration allows none.

alter table kernel.execution add column if not exists outcome_max_repairs integer not null default 0;

create table if not exists kernel.repair_item (
    execution_id text not null references kernel.execution (execution_id),
    round integer not null,
    work_item_name text not null,
    target text not null,
    kind text not null,
    agent text not null,
    answers_version integer not null,
    answers_hash text not null,
    criteria text not null,
    primary key (execution_id, round)
);
