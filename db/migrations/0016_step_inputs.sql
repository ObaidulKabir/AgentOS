-- The versions a step pinned when it began (ADR-0041 decision 4), as a JSON list of artifact references.
-- Null for a step that pinned nothing, including every step written before this migration.

alter table kernel.step add column if not exists inputs text;
