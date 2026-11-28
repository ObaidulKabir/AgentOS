# Database migrations

Plain, numbered, forward-only SQL migrations against PostgreSQL (ADR-0017). No ORM-generated migrations: the kernel's schema (leases, outbox, event log, idempotency records, step journal, timers — ADR-0003, ADR-0014, ADR-0016) is foundational enough to want hand-written, reviewed SQL.

## Convention

- `NNNN_description.sql`, zero-padded, strictly increasing, never renumbered or edited once merged.
- Each file is one transaction's worth of DDL/DML. Keep them small.
- A migration that changes a column's meaning ships as **add new → backfill → switch readers → drop old**, across several numbered files, never as a single destructive in-place change.
- Down-migrations are not maintained; recovery from a bad migration is a new forward migration.

## Applying migrations

A minimal runner (`AgentOS.Migrations`, to be added in workstream W2 alongside `AgentOS.Kernel`) will:
1. Ensure a `schema_migrations` tracking table exists.
2. Apply any `db/migrations/*.sql` file not yet recorded, in order, each in its own transaction.
3. Record its filename and checksum on success; refuse to start if a previously-applied file's checksum has changed.

Until that runner exists, apply files manually in order with `psql` against a target database, for local development and the spikes.
