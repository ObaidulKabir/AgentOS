-- How an artifact's content is written (ADR-0065, point 8): 'json' when it was checked against its declared type, null for text.
-- Artifacts published before this have no format.
alter table kernel.artifact add column if not exists format text;
