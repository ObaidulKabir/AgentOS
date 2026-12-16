-- The tools a model asked for in a turn, as JSON, so a resumed run rebuilds the conversation without asking again (ADR-0039 amendment).

alter table kernel.model_call add column if not exists tool_requests text;
