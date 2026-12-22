-- Hand-overs of a work item to an external agent (ADR-0055): one row per delegation, holding the declared agent and skill,
-- the Agent Card hash it was admitted against, and the price reserved from the money budget. The row is written in the
-- same transaction as the admitted command, before anything is sent to the external agent.

create table if not exists kernel.external_delegation (
    execution_id text not null references kernel.execution (execution_id),
    ordinal integer not null,
    work_item_name text not null,
    delegator text not null,
    agent text not null,
    skill text not null,
    card_hash text not null,
    reserved_usd numeric(18, 6) not null,
    status text not null check (status in ('Requested')),
    primary key (execution_id, ordinal)
);
