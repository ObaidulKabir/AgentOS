-- Work items created by a split (ADR-0043): their parent, depth, the agent they run under, their part of the work, and the
-- siblings they wait for, as a JSON list of full names. The step's agent says who may split its work item.

create table if not exists kernel.split_item (
    execution_id text not null references kernel.execution (execution_id),
    ordinal integer not null,
    work_item_name text not null,
    parent text not null,
    depth integer not null,
    agent text not null,
    instruction text not null,
    after_items text not null,
    primary key (execution_id, work_item_name)
);

alter table kernel.step add column if not exists agent text;
