-- What a tool call sends, and whether sending has begun (ADR-0064, points 2 and 3). A call admitted before this has neither: it stays
-- null, and a run that resumes treats it as before.
alter table kernel.capability_call add column if not exists arguments_json text;
alter table kernel.capability_call add column if not exists sending boolean;
