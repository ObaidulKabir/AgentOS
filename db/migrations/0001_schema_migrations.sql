-- Tracking table for the migration runner itself (db/migrations/README.md).
create table if not exists schema_migrations (
    filename    text primary key,
    checksum    text not null,
    applied_at  timestamptz not null default now()
);
