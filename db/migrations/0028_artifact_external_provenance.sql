-- External A2A provenance on published artifacts (ADR-0055, AC-1 and AC-10): records which external agent produced
-- the draft, its A2A task id, the Agent Card hash it was admitted against, and whether it is held for a person's check.

alter table kernel.artifact add column if not exists external_agent text;
alter table kernel.artifact add column if not exists external_task_id text;
alter table kernel.artifact add column if not exists external_card_hash text;
alter table kernel.artifact add column if not exists external_held boolean not null default false;
alter table kernel.artifact add column if not exists external_hold_reason text;
