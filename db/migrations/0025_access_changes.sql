-- Audit log of access registry changes (ADR-0046, AOS-REQ-ACCESS-ADMIN-API AC-2).
create table if not exists kernel.access_change (
    sequence    bigint generated always as identity primary key,
    tenant_id   text        not null,
    actor_id    text        not null,
    occurred_at timestamptz not null,
    kind        text        not null,
    target      text        not null,
    summary     text        not null
);

create index if not exists ix_access_change_tenant_seq
    on kernel.access_change (tenant_id, sequence);
