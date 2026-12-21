# Agent OS — Security Questionnaire Answers

Standard answers for security, privacy, and compliance reviewers evaluating Agent OS (ADR-0046, ADR-0054). All answers describe what is implemented today and state current MVP boundaries plainly.

## 1. Deployment, data residency & network boundaries

**Q: Where does customer data live?**
In self-hosted deployments, all execution state, events, artifacts, and access records stay in the customer's own PostgreSQL 18 database. Agent OS has no vendor-hosted data plane in self-hosted mode.

**Q: Does Agent OS send telemetry, usage metrics, or update checks back to its makers?**
No. Neither the `aos` CLI nor the `agentos-api` container image phones home. Every release is verified on a network-isolated runner (`--network none` / `strace` connect audit for the CLI, and an `--internal` Docker network for the server image) before publication.

**Q: Can Agent OS run in an air-gapped or private network?**
Yes. The server image downloads nothing at startup and can be mirrored to a private registry. It requires network access only to PostgreSQL and whichever model providers or MCP/HTTP tools the hosted application explicitly declares.

## 2. Authentication, authorization & tenant isolation

**Q: How are API callers authenticated?**
By default (`AGENTOS_AUTH=tokens`, ADR-0046), callers present asymmetric-signed OIDC/JWT bearer tokens (`RS256`/`384`/`512`, `PS256`/`384`/`512`, `ES256`/`384`/`512`) from issuers configured in `AGENTOS_ISSUERS`. Tokens are rejected over plain HTTP from non-loopback addresses. A development `local-headers` mode exists solely for loopback testing and refuses to start if bound to a non-loopback address.

**Q: How are permissions and tenant boundaries enforced?**
Every caller must be registered in the PostgreSQL-backed access registry (`AGENTOS_ACCESS`) for its tenant and issuer. Every mutating command and read request checks explicit grants (`StartExecution`, `ReadExecution`, etc.). Cross-tenant reads return `404 Not Found` so execution IDs cannot be probed across tenants.

**Q: Do health endpoints expose sensitive information?**
No. `GET /health/live` and `GET /health/ready` require no token and return only minimal liveness/readiness status (`{"status":"ok"}`, or `{"status":"unavailable"}` when the database does not answer) with no execution IDs, tenant names, settings, or error messages.

## 3. Secrets & credentials

**Q: How are database passwords and model provider API keys supplied?**
Only via runtime environment variables (or mounted files from the customer's secret store). Provider configs reference API keys by environment variable name (`apiKeyEnv`), never raw keys. No secrets are baked into container images or Compose files.

**Q: Are bearer tokens logged or persisted?**
No. Bearer tokens are validated in memory and never stored in PostgreSQL or written to logs.

## 4. Container & supply-chain security

**Q: Does the server container run as root?**
No. The `Dockerfile` switches to the built-in non-root `.NET` runtime user (`USER $APP_UID`, UID `1654`), and the server requires no write access to `/app`.

**Q: How are releases signed and verified?**
Every tagged release (`vX.Y.Z`) builds all channels from the same commit and publishes SHA-256 checksums (`SHA256SUMS.txt`), CycloneDX SBOMs (`*.cdx.json`) for every archive and container image, keyless Cosign/Sigstore signatures (`*.sigstore.json` and signed GHCR image digests), and GitHub build provenance attestations. Release notes include exact verification commands.

## 5. Auditability, Explain API & privacy

**Q: What audit trail does Agent OS keep?**
Every admitted command produces an ordered, immutable event in PostgreSQL (`kernel.execution_event`), including actor, origin (`Human`, `Agent`, `Application`, `System`), correlation/causation IDs, policy/autonomy decisions, budget reservations/settlements, and quality-gate verdicts.

**Q: Does the Explain API leak prompts or model outputs?**
No. By architectural decision (`AOS-DEC-EXPLAIN-WITHHOLDS-TEXT`), `GET /v1/executions/{id}/explanation` answers *why* a step acted as it did (what it read, which offering was chosen and why, commands and admission decisions, and gate verdicts) while withholding prompt, answer, and tool text.

## 6. Vulnerability reporting & current scope boundaries

**Q: How are security vulnerabilities reported?**
Privately, following [SECURITY.md](../../SECURITY.md) (GitHub private vulnerability reporting; never in public issues).

**Q: What is intentionally out of scope in the current MVP?**
Human approval routing UI, managed multi-tenant SaaS operations, crypto-shredding, micro-VM isolation (beyond .NET process/T0-T1 boundaries), and S3 object storage (not yet wired into the server). See [MVP Build Plan §3.2](../delivery/mvp-build-plan.md).
