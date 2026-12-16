-- Records that an execution crossed its soft budget threshold, and the profile each agent was
-- switched to, so a resumed run keeps the switch and does not react twice.

alter table kernel.execution add column if not exists budget_threshold_reached boolean not null default false;

create table if not exists kernel.agent_profile (
    execution_id text not null references kernel.execution (execution_id),
    agent text not null,
    profile text not null,
    primary key (execution_id, agent)
);
