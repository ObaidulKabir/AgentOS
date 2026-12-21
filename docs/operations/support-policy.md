# Support and release policy

This policy states which Agent OS versions receive fixes and how security issues are handled (ADR-0054, `AOS-REQ-RELEASE-CHANNELS` AC-6).

## Version numbering

Agent OS uses [Semantic Versioning](https://semver.org/) (`MAJOR.MINOR.PATCH`). Every release tag `vX.Y.Z` builds and publishes all channels from the same commit with the same version:

- The `aos` .NET global tool (`AgentOS.Cli` on NuGet)
- Self-contained `aos` binaries on GitHub Releases
- The `agentos-api` container image on GitHub Container Registry

## Which versions get fixes

| Release track | Bug fixes | Security fixes | Status |
|---|---|---|---|
| **Latest release** (`current`) | Yes | Yes | Active |
| **Previous minor release** (`current - 1`) | No | Yes, for `[OWNER DECISION REQUIRED: security-fix window, e.g. 90 days or 6 months after the next minor release]` | Security-only |
| **Older releases** | No | No | End of life — upgrade to the latest release |
| **Pre-releases** (`-rc.N`, `-preview.N`) | No | No | Verification only; not supported for production |

> **Owner decision pending:** The exact length of the security-fix window for the previous minor release (`current - 1`) is the product owner's decision (ADR-0054, `AOS-Q-NAME-DOMAIN-POSITIONING`) and will replace the placeholder above before the first stable `1.0.0` release.

## Security fixes

Report suspected security vulnerabilities privately following [SECURITY.md](../../SECURITY.md) — never in public issues or discussions. Security fixes are released as patch versions on the supported tracks above.

## Dependencies

- **PostgreSQL:** Agent OS tracks the PostgreSQL major version listed in [System requirements](system-requirements.md) (currently PostgreSQL 18).
- **.NET:** Agent OS tracks the .NET version pinned in `global.json` (currently .NET 10).
