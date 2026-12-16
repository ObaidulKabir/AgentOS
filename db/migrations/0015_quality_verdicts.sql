-- Quality verdicts on each draft of a work item's output, kept as evidence (ADR-0031). A verdict names its draft by turn.

create table if not exists kernel.verdict (
    execution_id text not null references kernel.execution (execution_id),
    work_item_name text not null,
    draft integer not null,
    criterion text not null,
    passed boolean not null,
    factual integer not null,
    uncited text not null,
    valid_ids text not null,
    primary key (execution_id, work_item_name, draft, criterion)
);
