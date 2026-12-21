-- Records the checked package an execution runs from: the SHA-256 of its lock and its
-- version (ADR-0045), so a host running another package does not resume it.
-- Executions started from compiled source, and those created before this migration, have none.

alter table kernel.execution add column if not exists package_identity text;
alter table kernel.execution add column if not exists package_version text;
