-- One model call per turn of a work item, so a tool loop can make several calls (ADR-0039 amendment).
-- Existing calls are turn 1. A turn is identified by its work item and number.

alter table kernel.model_call add column if not exists turn integer not null default 1;
alter table kernel.model_call drop constraint if exists model_call_pkey;
alter table kernel.model_call add primary key (execution_id, work_item_name, turn);
