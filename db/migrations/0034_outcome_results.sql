-- The result of every criterion behind a verdict on the outcome: score, rule, confidence, rationale and evidence (ADR-0063, point 7).
alter table kernel.outcome_verdict add column if not exists results text not null default '[]';
