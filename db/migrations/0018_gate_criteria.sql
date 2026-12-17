-- Criterion results become general (ADR-0044): an outcome, whether the criterion is mandatory, a score, a confidence, a
-- rationale and evidence, in place of the citation check's own fields. A gate verdict is recorded per draft.

alter table kernel.verdict add column if not exists outcome text;
update kernel.verdict set outcome = case when passed then 'Passed' else 'Failed' end where outcome is null;
alter table kernel.verdict alter column outcome set not null;
alter table kernel.verdict add column if not exists mandatory boolean not null default true;
alter table kernel.verdict add column if not exists score numeric;
alter table kernel.verdict add column if not exists confidence numeric;
alter table kernel.verdict add column if not exists rationale text;
alter table kernel.verdict add column if not exists evidence text not null default '[]';
alter table kernel.verdict drop column if exists passed;
alter table kernel.verdict drop column if exists factual;
alter table kernel.verdict drop column if exists uncited;
alter table kernel.verdict drop column if exists valid_ids;

create table if not exists kernel.gate_verdict (
    execution_id text not null references kernel.execution (execution_id),
    work_item_name text not null,
    draft integer not null,
    contract text not null,
    outcome text not null,
    not_passed text not null,
    primary key (execution_id, work_item_name, draft)
);
