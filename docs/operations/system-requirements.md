# System requirements

This page lists what you need to run each Agent OS release channel (ADR-0054, `AOS-REQ-RELEASE-CHANNELS` AC-6).

## Developer CLI (`aos`)

### Self-contained binaries (GitHub Releases)

No .NET runtime or SDK is required.

| Operating system | CPU architectures | Minimum OS version |
|---|---|---|
| Windows | `x64`, `arm64` | Windows 10 (1607+) / Windows 11 / Windows Server 2019+ |
| macOS | `arm64` (Apple Silicon), `x64` (Intel) | macOS 13 (Ventura) or later |
| Linux | `x64`, `arm64` | glibc-based distributions (Ubuntu 22.04+, Debian 12+, RHEL 9+) |

### .NET global tool (`AgentOS.Cli` on NuGet)

- **.NET SDK:** 10.0 (`10.0.x`, matching `global.json`).
- **Operating systems & CPUs:** any platform supported by the .NET 10 SDK.

### Local hardware

- **Memory:** 512 MB free RAM (1 GB recommended when running multi-agent applications with PostgreSQL locally).
- **Disk:** 150 MB for the CLI binary and application packages.
- **Database:** none required for `aos run --local` (in-memory store by default). Optional PostgreSQL 18 if `AGENTOS_POSTGRES` is set.

## Self-hosted server (`agentos-api` container image)

| Requirement | Specification |
|---|---|
| Container platforms | Linux containers on `linux/amd64` and `linux/arm64` |
| Container runtime | Docker Engine 24+ with Docker Compose v2.24+, or Kubernetes 1.28+ |
| PostgreSQL | **PostgreSQL 18** (major version 18; `postgres:18-alpine` in `infra/compose.yaml`) |
| Object storage | **Not used in this release.** The server does not read or require an S3-compatible store yet; `infra/compose.yaml` will add one when object storage is wired in (ADR-0054). |
| Memory (single-machine stack) | Minimum 1 GB RAM for `api` + PostgreSQL (4 GB recommended for Docker Desktop + concurrent executions) |
| Disk | Minimum 1 GB free for images and database growth (5 GB recommended for local trial/builds) |
| Network | Outbound internet access is **not** required to start or serve recorded/private workloads. Only connectivity to PostgreSQL and any model providers or tools declared by the hosted application is needed. Agent OS sends no telemetry or update checks to its makers. |
