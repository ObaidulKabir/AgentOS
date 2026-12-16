-- Directed collaboration spaces and their conversations (ADR-0042). Each space belongs to one execution.
-- A message refers to at most one artifact version (ADR-0041); its three columns are null when there is none.

create table if not exists kernel.space (
    execution_id text not null references kernel.execution (execution_id),
    name text not null,
    pattern text not null,
    members text not null,
    primary key (execution_id, name)
);

create table if not exists kernel.interaction (
    execution_id text not null references kernel.execution (execution_id),
    space_name text not null,
    sequence integer not null,
    sender text not null,
    recipient text not null,
    kind text not null,
    content text not null,
    artifact_work_item text,
    artifact_version integer,
    artifact_hash text,
    primary key (execution_id, space_name, sequence)
);
