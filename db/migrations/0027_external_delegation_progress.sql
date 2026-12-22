-- An external delegation's progress (ADR-0055, point 5): the host records when it is about to send it, the external agent's
-- task id once known and the state that agent last reported, and why it failed or is held. A held delegation's outcome is
-- unknown, so a person decides; it keeps its reservation meanwhile.

alter table kernel.external_delegation drop constraint if exists external_delegation_status_check;
alter table kernel.external_delegation add constraint external_delegation_status_check
    check (status in ('Requested', 'Sending', 'Running', 'Completed', 'Failed', 'Held'));
alter table kernel.external_delegation add column if not exists task_id text;
alter table kernel.external_delegation add column if not exists task_state text;
alter table kernel.external_delegation add column if not exists reason text;
