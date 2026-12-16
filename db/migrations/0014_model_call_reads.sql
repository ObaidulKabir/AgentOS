-- The messages a model call read from its directed space (ADR-0042 rule 6), so a trace shows what each call was told.

alter table kernel.model_call add column if not exists reads text;
