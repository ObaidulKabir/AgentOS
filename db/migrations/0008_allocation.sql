-- The offering chosen for each work item, so a resumed run keeps the choice it recorded.

create table if not exists kernel.allocation (
    execution_id text not null references kernel.execution (execution_id),
    work_item_name text not null,
    profile text,
    offering_id text not null,
    primary key (execution_id, work_item_name)
);
