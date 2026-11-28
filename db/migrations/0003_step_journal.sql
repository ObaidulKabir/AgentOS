-- Adds the step journal for databases created before it was part of 0002.
-- Fresh databases get the table from 0002. This statement is safe to run once.

create table if not exists kernel.step (
    execution_id   text not null references kernel.execution (execution_id),
    ordinal        integer not null,
    work_item_name text not null,
    step_number    integer not null,
    outcome        text,
    primary key (execution_id, work_item_name)
);
