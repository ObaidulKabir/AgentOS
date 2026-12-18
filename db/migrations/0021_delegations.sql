-- Delegations of an open work item (ADR-0051): one row per link in the chain, from the delegator to the delegatee.
-- A link is Proposed until the delegatee accepts it; acceptance moves the open step to the delegatee. The chain is
-- read back ordered by ordinal, so it is the chain so far.

create table if not exists kernel.delegation (
    execution_id text not null references kernel.execution (execution_id),
    ordinal integer not null,
    work_item_name text not null,
    delegator text not null,
    delegatee text not null,
    depth integer not null,
    status text not null check (status in ('Proposed', 'Accepted')),
    handoff text not null,
    primary key (execution_id, ordinal)
);
