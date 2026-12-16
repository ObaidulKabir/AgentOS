-- Capability (tool) calls for each work item, journaled before they are sent and answered after (ADR-0039).
-- A resumed run reuses a recorded answer and does not send the call again.

create table if not exists kernel.capability_call (
    execution_id text not null references kernel.execution (execution_id),
    ordinal integer not null,
    work_item_name text not null,
    capability text not null,
    effect_class text not null,
    idempotency_key text not null,
    status integer,
    body text,
    primary key (execution_id, ordinal),
    unique (execution_id, work_item_name, idempotency_key)
);
