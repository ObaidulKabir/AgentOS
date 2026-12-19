-- Records the tokens reserved for a model call and the tokens the provider reported,
-- so a token budget counts a reservation until the call settles (ADR-0007).
-- Calls recorded before this migration have no reservation and no usage.

alter table kernel.model_call add column if not exists reserved_tokens bigint;
alter table kernel.model_call add column if not exists actual_tokens bigint;
