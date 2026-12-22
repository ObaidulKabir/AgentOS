# Settings reference

Every setting Agent OS reads from the environment is listed below. Names match the code in `src/AgentOS.Api/Program.cs`, `src/AgentOS.Api/ExecutionApi.cs`, `src/AgentOS.Cli/Cli.cs`, and `infra/compose.yaml`.

Secrets are never baked into container images or Compose files; supply them through your platform's secret store or runtime environment.

## Server (`AgentOS.Api`)

### Storage

| Variable | Required | Default | Secret | Description |
|---|---|---|---|---|
| `AGENTOS_POSTGRES` | Yes for `migrate` and production; optional for local dev | *(unset → in-memory store)* | Yes (contains DB password) | Npgsql connection string for PostgreSQL 18 (for example `Host=postgres;Port=5432;Database=agentos;Username=postgres;Password=...`). Required by `AgentOS.Api migrate`. |

### Authentication & access (ADR-0046)

| Variable | Required | Default | Secret | Description |
|---|---|---|---|---|
| `AGENTOS_AUTH` | No | `tokens` (when unset or empty) | No | Caller authentication mode: `tokens` (bearer JWTs from OIDC issuers in `AGENTOS_ISSUERS`, checked against the access registry) or `local-headers` (trusts `X-AgentOS-Tenant` and `X-AgentOS-Principal` on loopback only; refused if bound to a non-loopback address). Any other value exits with code `2`. |
| `AGENTOS_ISSUERS` | Yes in `tokens` mode | *(unset → every token refused)* | No | Path to a JSON file listing trusted OpenID Connect issuers (`{ "issuers": [{ "alias", "url", "audience", "tenant" \| "tenantClaim" }] }`). Issuer URLs must use `https://` (or `http://localhost` / loopback for local development). |
| `AGENTOS_ACCESS` | No | *(unset → existing DB registry)* | No | Path to a JSON access file seeding tenants, principals, grants, and role bindings into the access registry at startup. Applied idempotently. When backed by PostgreSQL, every host refreshes its in-memory registry snapshot from the database every **5 seconds** (`AccessRegistry.DefaultRefreshInterval`), so changes and revocations made on one host take effect on all hosts sharing the database within 5 seconds without a restart. |
| `AGENTOS_TRUSTED_PROXIES` | No | *(unset → no forwarded headers trusted)* | No | Comma-separated IP addresses of reverse proxies whose `X-Forwarded-For` and `X-Forwarded-Proto` headers are trusted. Non-IP entries exit with code `2`. |
| `AGENTOS_TENANT` | No | `local` | No | Tenant ID in which a hosted application (`AGENTOS_APP`) is deployed. Requests from other tenants receive `404` for that application. |

### Hosted application, models & quality

| Variable | Required | Default | Secret | Description |
|---|---|---|---|---|
| `AGENTOS_APP` | No | *(unset → API records starts only)* | No | Path to an application to host in the background execution worker: an `.aol` file, compiled at start, or an `.aopkg` package from `aos build`, checked against its lock and hosted as built. An altered package stops the API from starting (exit code `1`). Each execution records the package it started from, and a host running another package does not resume it (`409`). |
| `AGENTOS_OFFERING` | Conditional | *(unset)* | No | Single pinned model offering ID. When `AGENTOS_APP` is set, supply **exactly one** of `AGENTOS_OFFERING` or `AGENTOS_OFFERINGS`. |
| `AGENTOS_OFFERINGS` | Conditional | *(unset)* | No | Path to an offerings catalog JSON file for model selection. Mutually exclusive with `AGENTOS_OFFERING`. |
| `AGENTOS_RECORDING` | Conditional | *(unset)* | No | Path to a recorded-response text file used instead of live model calls (zero network calls). When `AGENTOS_APP` is set, supply **exactly one** of `AGENTOS_RECORDING` or `AGENTOS_PROVIDERS`. |
| `AGENTOS_PROVIDERS` | Conditional | *(unset)* | No | Path to a providers JSON file mapping offering IDs to provider connections (`apiBaseUrl`, `modelId`, `apiKeyEnv`, optional `adapter`). Mutually exclusive with `AGENTOS_RECORDING`. |
| `AGENTOS_AGENTS_FILE` | No | *(unset → no external agents)* | No | With `AGENTOS_APP`: path to the external agents file (ADR-0055), `{ "agents": [{ "name", "card", "skill", "pricePerTaskUsd", "keyVariable", "recognisesDuplicates", "pollSeconds", "timeLimitMinutes" }] }`. `card` must be `https://` (or `http://` on this machine). `keyVariable` names the environment variable holding the agent's key; the file never holds a key. `recognisesDuplicates` (default `false`) allows a message whose reply was lost to be sent again under the same id; otherwise such a delegation is held for a person. `pollSeconds` (1–3600, default 15) and `timeLimitMinutes` (1–10080, default 60) set how the agent's task is followed. Every card is read at start: an unreadable card, or one without its declared skill, stops the API (exit code `1`), naming the agent. |
| `AGENTOS_QUALITY` | No | *(unset)* | No | Path to a quality-gate configuration JSON file binding evaluators, calibration records, and judge offerings for the hosted application. |
| *Provider API key env vars* | When `AGENTOS_PROVIDERS` is used | *(none)* | Yes | Each provider entry in `AGENTOS_PROVIDERS` names an environment variable via `apiKeyEnv` (for example `OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, `OPENROUTER_API_KEY`) from which the key is read at startup. |

### HTTP host & runtime

| Variable | Required | Default | Secret | Description |
|---|---|---|---|---|
| `ASPNETCORE_HTTP_PORTS` | No | `8080` (in container image) | No | HTTP port(s) Kestrel listens on when `ASPNETCORE_URLS` is not set. |
| `ASPNETCORE_HTTPS_PORTS` | No | *(unset)* | No | HTTPS port(s) Kestrel listens on when TLS is configured directly on Kestrel. |
| `ASPNETCORE_URLS` | No | *(unset)* | No | Explicit Kestrel bind URLs (for example `http://127.0.0.1:8080` or `https://+:8443`). Overrides `ASPNETCORE_HTTP_PORTS` / `ASPNETCORE_HTTPS_PORTS`. |
| `DOTNET_CLI_TELEMETRY_OPTOUT` | No | `1` (in container image) | No | Disables .NET CLI telemetry. |

## CLI (`aos`)

| Variable | Required | Default | Secret | Description |
|---|---|---|---|---|
| `AGENTOS_POSTGRES` | No | *(unset → in-memory store)* | Yes | When set during `aos run --local`, persists execution state and events to PostgreSQL instead of memory. |
| *Provider / tool env vars* | When `--providers` or `--tools` is used | *(none)* | Yes | Environment variables named by `apiKeyEnv` (in `--providers` JSON) or header/auth env references (in `--tools` JSON). |

## Docker Compose (`infra/compose.yaml`)

| Variable | Required | Default | Secret | Description |
|---|---|---|---|---|
| `POSTGRES_PASSWORD` | Yes | *(none — Compose refuses to start if unset)* | Yes | Password for the `postgres` superuser inside `infra/compose.yaml`, passed into both `postgres` and `AGENTOS_POSTGRES`. |
