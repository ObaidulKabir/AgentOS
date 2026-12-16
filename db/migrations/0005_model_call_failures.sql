-- Counts failed attempts at a journaled model call and keeps the last reason, so a call that
-- keeps failing ends its execution instead of being retried on every resume.
-- Calls recorded before this migration start with no failed attempts.

alter table kernel.model_call add column if not exists failed_attempts integer not null default 0;
alter table kernel.model_call add column if not exists last_failure text;
