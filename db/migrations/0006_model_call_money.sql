-- Records what each model call reserved and what it actually cost, so the money budget counts
-- a reservation until the call settles, and recovery re-derives the same spend.
-- Calls recorded before this migration have no reservation and no cost.

alter table kernel.model_call add column if not exists reserved_usd numeric;
alter table kernel.model_call add column if not exists actual_usd numeric;
