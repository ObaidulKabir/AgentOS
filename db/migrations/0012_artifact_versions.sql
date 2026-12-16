-- Artifact versions and content hashes, and the artifact versions each model call read (ADR-0041).
-- Existing artifacts are version 1; their hash is computed from the stored content, the same way the kernel computes it.

alter table kernel.artifact add column if not exists version integer not null default 1;
alter table kernel.artifact add column if not exists content_hash text;
alter table kernel.artifact drop constraint if exists artifact_pkey;
alter table kernel.artifact add primary key (execution_id, work_item_name, version);
update kernel.artifact set content_hash = encode(sha256(convert_to(content, 'UTF8')), 'hex') where content_hash is null;

alter table kernel.model_call add column if not exists inputs text;
