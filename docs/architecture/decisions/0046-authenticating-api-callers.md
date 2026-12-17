# 0046 — API callers authenticate with bearer tokens from a configured OpenID Connect issuer; a registry of tenants, principals and grants decides what they may do

| Field | Value |
|---|---|
| Status | Accepted (2026-12-17). Built; see Built below |
| Date | 2026-12-17 |
| Affects | Charter §13 (multi-tenancy, identity, role and capability-based permissions, audit); Domain Model §11.1 (Principal), §11.3 (PermissionGrant), §11.6 (AuditRecord); Runtime admission stage 3 (Authentication), §13.1 (tenant isolation); AOL §4 (`requires role`); the REST API `/v1/executions`; MVP Definition of Done item 11 |
| Builds on | [ADR-0004](0004-admission-of-all-state-changes.md) (every state change is admitted), [ADR-0005](0005-default-deny-and-non-widening-delegation.md) (default deny; a grantor grants only what it holds), [ADR-0017](0017-ports-and-postgresql-first-mvp.md) (ports) |
| Work item | DevWeave requirement `AOS-REQ-API-AUTHENTICATION` (AC-1 to AC-8), proposed with this build; its work item follows the requirement's review |

## Context

The REST API is the way other applications start and follow executions, and today anyone who can reach it can act as anyone:

- The API reads the tenant and the principal from the `X-AgentOS-Tenant` and `X-AgentOS-Principal` headers and trusts them.
- Admission's Authentication stage checks only that the claimed issuer is a known principal. Known principals and grants are built in memory when the host starts, and the API knows one caller, `aos-api` in tenant `local`.
- A grant is `(tenant, principal, action)`. The shape ADR-0005 locked (Domain Model §11.3) is `(principal, action, resource pattern, conditions, scope, expiry, grantor)`.
- Reading an execution or its events checks only that the tenant header matches. There is no right to read.
- A tenant is any text a caller sends.
- `requires role editor` declares a human role the environment maps to principals, for approvals, waivers and notifications (AOL §4). Nothing maps roles, and a deployment ignores the declaration without saying so.
- DevWeave's technology profile for the project names JWT bearer tokens.

Agents and the OS's own services issue commands inside the host and never call the API. Agent-instance tokens (Runtime §13.2) secure that path and are outside this decision.

## Decision

1. **The host authenticates; admission authorizes.** The API host verifies the caller, then submits commands as the resulting principal. Admission keeps both its Authentication stage, which checks that the issuer is a registered principal, and its Permission stage, which checks grants. A verified token proves who the caller is, never what the caller may do.
2. **Callers present a bearer token from a configured OpenID Connect issuer.** The host verifies the token's signature with the keys the issuer publishes, found through the issuer's metadata, and checks the issuer, the audience and the expiry, allowing at most two minutes of clock difference. Any standard issuer works, and AgentOS has no code for any one provider. A host may trust several issuers; its configuration gives each one's URL, expected audience and a short alias.
3. **A token maps to a principal and a tenant.**
   - The principal id is `<issuer alias>:<sub>`, so two issuers never produce the same principal.
   - The tenant comes from the issuer's configuration: either one fixed tenant, or a named claim whose value must be a tenant registered for that issuer.
   - The registry, not the token, says whether a principal is a person or a service.
4. **A registry of tenants, principals and grants.** It is kept in the execution store, PostgreSQL or the in-memory store for tests, and survives restarts. A token whose tenant or principal is not registered is refused: an authenticated caller holds nothing until granted (ADR-0005). The first tenant, its administrator and their grants come from a bootstrap file the host reads at startup. Reading the same file again changes nothing.
5. **Grants take their locked shape.** This step builds the resource pattern (such as `application:MarketBrief` or `execution:*`), the scope (a tenant or an application), the expiry and the grantor. Conditions wait for CEL over commands; until then a grant with conditions is refused when it is loaded, never read as unconditional. A grantor grants only what it holds and may delegate (ADR-0005), and granting is itself the action `access.grant`.
6. **Reading is a right.** The new action `execution.read` covers an execution, its events and its event stream. The stream takes the same header; browser clients, whose `EventSource` cannot send one, wait for Studio's design.
7. **Answers do not leak.** A missing or invalid token gets 401 with `WWW-Authenticate: Bearer`. A valid token whose principal is unregistered or not granted gets 403. An execution of another tenant gets 404, so its existence is not revealed.
8. **Tokens travel only over HTTPS.** The host refuses a token sent over plain HTTP except from this machine. Behind a proxy that ends TLS, it trusts the forwarded scheme only from proxies its configuration names.
9. **Other applications use client credentials from the same issuer.** An application gets its token from the issuer under its own client registration and is registered as a service principal. AgentOS issues no API keys and stores no caller secrets.
10. **The deployment binds roles.** A role binding maps an application's `requires role` to registered principals or to values of an issuer's group claim. Approvals, waivers and notifications read the bindings when they are built. Until then, a deployment warns for each required role that has no binding.
11. **Local development keeps the headers only on request.** `AGENTOS_AUTH=local-headers` accepts the two headers, only while the server listens on this machine, and the host warns at startup. In every other case the headers are ignored.
12. **What is recorded.** The issuer recorded with every admitted command is the registered principal. Tokens are never stored or logged.

## Alternatives considered

- **API keys issued by AgentOS.** Simple for scripts, but AgentOS would store, rotate and revoke caller secrets. A key could later be another credential that maps to a principal the same way.
- **Authentication at a reverse proxy, which passes identity headers.** Common, but a request that reaches the host around the proxy can claim any identity. AgentOS verifies what it acts on.
- **A provider's SDK, such as Microsoft.Identity.Web for Entra ID.** Less configuration, but it ties AgentOS to one provider.
- **Client certificates (mutual TLS).** Strong for services, heavy for people, and it needs a certificate authority. It may come later for service callers.
- **Authority from token claims, such as roles or scopes in the token.** No registry is needed, but the identity provider would then decide what callers may do in AgentOS, and grants could not be scoped, expired, delegated by a grantor or audited there, which ADR-0005 requires.

## Consequences

- Every API call needs a token. Tests need a local test issuer that signs tokens.
- A deployment needs a trusted issuer and a bootstrap file. `aos run --local` does not change, because it calls no API.
- Grants become stored data, with a migration. The catalog a deployment builds keeps its own grants for agents and the quality engine, and reads callers' grants from the registry.
- Granting beyond the bootstrap file needs an admin API, the next step after this one.
- Admission's stages do not change; only where the issuer comes from does.

Not covered: agent-instance tokens (Runtime §13.2), a secrets store (§13.3), database-level tenant isolation (§13.1), hash-chained audit (§13.4), grant conditions, an admin API or Studio screens for grants, and browser access to the event stream.

## Decisions taken on acceptance

The proposed answers to all eight open questions were accepted: any OpenID Connect issuer by configuration; client credentials for other applications, with no API keys; several tenants from the start; principals as `<issuer alias>:<sub>`, with the tenant from configuration or a named claim and the kind from the registry; a bootstrap file now and an admin API next, both checked as `access.grant`; roles bound by the deployment and reported until approvals exist; a local header mode on this machine only; and browser access to the stream left to Studio.

## Decided while building

1. **An application is named through the resource pattern.** A grant's scope is its tenant. A start names its execution and its application, a read names both, and every other command names only its execution, because admission decides permission before it reads the execution (ADR-0004). A grant permits a request when it covers any resource the request names.
2. **A grantor's authority must trace back to the host.** A grant with a grantor is accepted only when the grantor holds `access.grant` and the granted action, over a resource that covers it, for at least as long, through grants that are themselves backed, ending in one the bootstrap file installed. A cycle of grantors backs nothing.
3. **Tokens.** The issuer a token names only chooses which keys to try; validation then checks it. Only asymmetric signatures are accepted. When a token's key is not among the issuer's keys, the keys are fetched again once, so a rotation does not lock callers out. An issuer's URL must use https, or http on this machine.
4. **Answers.** A token over plain http from another machine gets 400, "Tokens are accepted only over HTTPS." An unregistered tenant, a tenant that does not trust the token's issuer, and an unregistered principal all get the same 403, so none can be probed for.
5. **A hosted application lives in one tenant**, the one `AGENTOS_TENANT` names (default `local`). To callers of every other tenant it is not deployed, and their starts get 404.
6. **The local header mode refuses to start** on any listen address that is not this machine's, and refuses requests that do not come from this machine.
7. **The registry is read from memory** and updated by every change this host makes. A change another host makes is seen after a restart; several hosts sharing one registry need a refresh, which waits for the admin API.
8. **Configuration.** `AGENTOS_AUTH` (unset for tokens, or `local-headers`), `AGENTOS_ISSUERS` (the issuers file), `AGENTOS_ACCESS` (the bootstrap file), `AGENTOS_TENANT` and `AGENTOS_TRUSTED_PROXIES`. Expiry times in the access file must carry their offset.
9. **Callers a deployment declares** may read what they start: they get `execution.read` with `execution.start` and `execution.cancel`.
10. **A dependency advisory.** The token libraries depend on `Microsoft.Bcl.Cryptography` 10.0.2, which has a high severity advisory (GHSA-jhxf-6qff-p2jg). The API references 10.0.16 directly.

## Built

- **Kernel.** A grant has a resource pattern, an expiry and a grantor, and admission matches them at the time of the command. The access registry holds tenants, principals, grants and role bindings behind the `IAccessStore` port. It checks every change, including each grantor's chain, before storing it. An admission catalog made `WithAccess` treats registered principals as known and their grants as its own. `AdmissionPipeline.Permits` answers for checks that are not commands, such as reads.
- **PostgreSQL.** Migration `0019_access_registry.sql` adds the registry's four tables, and `PostgresAccessStore` saves each change in one transaction.
- **Runtime.** `AccessFile` reads the bootstrap file and refuses unknown fields and grants with conditions. A deployment reports each required role that has no binding, and gives the callers it declares `execution.read`.
- **API.** `TokenAuthenticator` verifies tokens from the issuers file, and `ApiAccess` turns a request into a caller: by token and registry, or by header in the local mode. Every endpoint identifies its caller first, reads check `execution.read`, and the answers are 401, 403 and 404 as decided. Forwarded headers are believed only from the listed proxies.
- **Tests.** Kernel: resource patterns; application-scoped starts; expiry; registered callers known only in their tenant; the registry's refusals, each leaving nothing stored; grantor chains; idempotent changes. PostgreSQL: the registry survives a reopen. Runtime: the bootstrap file and its refusals; role reports; callers' read grants. API: a token's identity wins over the headers; a service acts with origin `Application`; seven kinds of invalid token; one answer for every unregistered caller; a caller without a grant; reads that need the right and stay in their tenant; plain http from elsewhere; the local mode on this machine only; issuers files that cannot be trusted. A mutation check showed that removing the issuer check or the read check fails a test.

## Not built

- An admin API for grants, and refreshing the registry across hosts.
- Grant conditions, and enforcing roles, which waits for approvals, waivers and notifications.
- Agent-instance tokens, a secrets store, database-level tenant isolation and hash-chained audit.
- Browser access to the event stream, tokens in the .NET client SDK, and HTTPS hosting with a container image.

## Open questions for review

1. Should AgentOS accept any OpenID Connect issuer by configuration, rather than build for one provider? Proposed: yes. Which provider the first deployment uses then only changes configuration.
2. Should other applications authenticate with client credentials from the issuer, with no AgentOS API keys for now? Proposed: yes.
3. Should the registry hold several tenants from the start, with a single-tenant deployment configured as an issuer bound to one tenant? Proposed: yes.
4. Is a principal `<issuer alias>:<sub>`, its tenant fixed by configuration or read from a named claim, and its kind recorded in the registry? Proposed: yes.
5. Are grants administered by a bootstrap file now and an admin API next, both checked as `access.grant`? Proposed: yes.
6. Does the deployment bind roles to principals or to group claim values, enforced once approvals and waivers exist, and warned about until then? Proposed: yes.
7. Should a header mode for local development remain, accepted only on this machine and warned about? Proposed: yes.
8. Should browser access to the event stream wait for Studio's design? Proposed: yes.
