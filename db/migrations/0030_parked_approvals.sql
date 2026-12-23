-- A parked command is private execution state. The public event contains only its identity and hash.
create table kernel.approval (
    execution_id text not null references kernel.execution (execution_id),
    approval_id text not null,
    requested_revision bigint not null,
    command_json text not null,
    command_hash text not null,
    resolution_key text not null,
    stage text not null,
    rule text not null,
    role text not null,
    status text not null,
    decider text,
    reason text,
    used boolean not null,
    deadline timestamptz not null,
    primary key (execution_id, approval_id)
);

create index approval_resolving on kernel.approval (execution_id, requested_revision)
    where status in ('Approved', 'Refused');
