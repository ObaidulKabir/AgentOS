-- Stores the input an execution was started with (Domain Model 12.1, Execution.inputs),
-- so every run of the execution, including recovery, uses the same one.
-- Executions created before this migration keep an empty input.

alter table kernel.execution add column if not exists input text not null default '';
