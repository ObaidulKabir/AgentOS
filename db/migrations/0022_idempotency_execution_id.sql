-- Remember which execution an idempotency key first named, so a replay that sends another
-- execution id still returns the original one (AOS-W-API-STREAM-HEADERS-AND-KEY-REPLAY).

alter table kernel.idempotency
    add column if not exists execution_id text not null default '';

alter table kernel.idempotency
    alter column execution_id drop default;
