-- Durable timers (ADR-0014 rule 6, ADR-0050): set, cancelled and fired by admitted commands, and stored with their execution.

create table if not exists kernel.timer (
    execution_id text not null references kernel.execution (execution_id),
    ordinal integer not null,
    name text not null,
    purpose text not null,
    due_at timestamptz not null,
    status text not null,
    primary key (execution_id, name)
);

-- What the timer service polls: only timers that can still fire.
create index if not exists timer_due on kernel.timer (due_at) where status = 'Set';
