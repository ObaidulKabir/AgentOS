-- The access registry (ADR-0046): tenants and the issuers whose tokens may name them, the principals registered in each
-- tenant, their grants in the shape Domain Model §11.3 locks (without conditions, which are refused when loaded), and the
-- principals and groups each application role reaches.

create table if not exists kernel.access_tenant (
    tenant_id text primary key,
    issuers text not null
);

create table if not exists kernel.access_principal (
    tenant_id text not null references kernel.access_tenant (tenant_id),
    principal_id text not null,
    kind text not null check (kind in ('Human', 'Service')),
    primary key (tenant_id, principal_id)
);

create table if not exists kernel.access_grant (
    tenant_id text not null,
    principal_id text not null,
    action text not null,
    resource text not null,
    expires timestamptz,
    grantor text,
    primary key (tenant_id, principal_id, action, resource),
    foreign key (tenant_id, principal_id) references kernel.access_principal (tenant_id, principal_id)
);

create table if not exists kernel.access_role (
    tenant_id text not null references kernel.access_tenant (tenant_id),
    application text not null,
    role text not null,
    principals text not null,
    groups text not null,
    primary key (tenant_id, application, role)
);
