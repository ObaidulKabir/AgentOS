-- Execution state, its event log, and idempotency records commit together (ADR-0003).
-- The lease row is the single-node fencing token. A commit that read an older epoch writes nothing.

create schema if not exists kernel;

create table kernel.lease (
    id    smallint primary key,
    epoch bigint not null
);

insert into kernel.lease (id, epoch) values (1, 1);

create table kernel.execution (
    execution_id     text primary key,
    tenant           text not null,
    application_name text not null,
    phase            text not null,
    revision         bigint not null
);

create table kernel.artifact (
    execution_id   text not null references kernel.execution (execution_id),
    ordinal        integer not null,
    work_item_name text not null,
    artifact_type  text not null,
    offering_id    text not null,
    content        text not null,
    primary key (execution_id, work_item_name)
);

create table kernel.step (
    execution_id   text not null references kernel.execution (execution_id),
    ordinal        integer not null,
    work_item_name text not null,
    step_number    integer not null,
    outcome        text,
    primary key (execution_id, work_item_name)
);

create table kernel.model_call (
    execution_id     text not null references kernel.execution (execution_id),
    ordinal          integer not null,
    work_item_name   text not null,
    offering_id      text not null,
    idempotency_key  text not null,
    content          text,
    primary key (execution_id, work_item_name)
);

create table kernel.execution_event (
    execution_id   text not null references kernel.execution (execution_id),
    sequence       bigint not null,
    event_id       text not null,
    type           text not null,
    type_version   integer not null,
    subject_kind   text not null,
    subject_id     text not null,
    tenant         text not null,
    occurred_at    timestamptz not null,
    actor_id       text not null,
    actor_origin   text not null,
    correlation_id text not null,
    causation_id   text not null,
    payload_json   text not null,
    primary key (execution_id, sequence)
);

create table kernel.tenant_rejection (
    tenant         text not null,
    sequence       bigint not null,
    event_id       text not null,
    type           text not null,
    type_version   integer not null,
    subject_kind   text not null,
    subject_id     text not null,
    execution_id   text not null,
    occurred_at    timestamptz not null,
    actor_id       text not null,
    actor_origin   text not null,
    correlation_id text not null,
    causation_id   text not null,
    payload_json   text not null,
    primary key (tenant, sequence)
);

create table kernel.idempotency (
    tenant          text not null,
    key             text not null,
    accepted        boolean not null,
    deciding_stage  text not null,
    rule            text not null,
    rejection_code  text,
    message         text not null,
    primary key (tenant, key)
);
