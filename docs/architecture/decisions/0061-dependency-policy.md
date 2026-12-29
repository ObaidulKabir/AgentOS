# 0061 — Third-party NuGet packages are pinned, licence-checked and reviewed before they enter the product

| Field | Value |
|---|---|
| Status | Accepted (2026-12-30). Built with this file: the version, vulnerability and licence checks in CI |
| Date | 2026-12-30 |
| Affects | Every project under `src/` and `tests/`; CI, the release workflow and the server image; `CONTRIBUTING.md`. Applies ADR-0017 and ADR-0054 "Licence" |
| DevWeave | AOS-ADR-0061-DEPENDENCY-POLICY, revision 3, approved on 2026-12-30. Built by AOS-W-DEPENDENCY-CHECKS |

## Context

AgentOS already references five NuGet packages: ModelContextProtocol 2.4.1, Npgsql 9.0.4, Microsoft.IdentityModel.JsonWebTokens and Microsoft.IdentityModel.Protocols.OpenIdConnect 8.25.0, and Microsoft.Bcl.Cryptography 10.0.16. With the packages those bring in, the product uses 23: 20 under MIT, 2 under Apache-2.0 and 1 (Npgsql) under the PostgreSQL licence, checked on 2026-12-30. A coding application built on AgentOS will need more.

- **Exposure.** A package runs inside the product, so a compromised or careless one can reach keys, data or the sign-in path.
- **Silent change.** Before this decision the repository had no lock files and no vulnerability or licence check in CI, so an indirect package's version could change without anyone deciding it.
- **Licence.** The project is Apache-2.0 (ADR-0054), so every package's licence must be compatible.
- **No outbound calls.** The release jobs verify that the `aos` binary makes no outbound calls on a clean machine. A package that phones home would break the release.
- **Boundaries.** ADR-0017 keeps the kernel and language projects free of provider and infrastructure packages. ADR-0058 treats install scripts and restore as risks that must be declared.

## Decision

1. **A third-party package enters the product only through a pull request** that names its licence, its reason and its version, and that the owner approves.
2. **Versions are exact**, locked in committed lock files and managed centrally.
3. **Allowed licences are MIT, Apache-2.0, BSD (2-clause and 3-clause), ISC and PostgreSQL.** Any other needs the owner's explicit approval, recorded with its reason.
4. **CI refuses** a package with a known vulnerability, found by the .NET SDK's built-in audit, or with a licence that is neither allowed nor approved.
5. **The release check refuses** a binary that makes outbound calls.
6. **The rules cover indirect packages too.**

## Options weighed

Weights: security exposure 5, getting security fixes in time 4, licence compliance 4, speed of building 3, upkeep effort 3.

| Option | For | Against |
|---|---|---|
| **A. Written rules, reviewed additions, enforced in CI (chosen)** | Uses MCP, PostgreSQL and sign-in libraries that are already proven. Each addition is reviewed and recorded in the pull request. Upgrades are deliberate, so behaviour changes are seen | The owner's time for every new package. The rules are only as good as the CI checks |
| B. A short approved list only, Microsoft and named packages | Smallest exposure. Every package is decided once | Every new package needs a decision item, which is slow. Still needs review rules for upgrades |
| C. No third-party packages; write everything ourselves | No outside code to trust | Sign-in token checks and database drivers written by hand are a larger security risk. Much slower to build |
| D. Copy needed source into the repository | Nothing is downloaded when the product is built. Code can be read in review | Security fixes do not arrive unless someone copies them. Licence notices and upgrades are done by hand |

## How it is enforced

| Rule | Where |
|---|---|
| Versions in one place | `Directory.Packages.props`. NuGet refuses a version in a project file, a floating version and an override; the check below refuses a range |
| Locked versions | A `packages.lock.json` beside every project, with a content hash for each package. Wherever the variable `CI` is `true`, as on GitHub, restore fails if a lock file does not match, and CI fails if one is missing. The `Dockerfile` asks for the same |
| Known vulnerabilities | NuGet's audit in every restore: direct and indirect packages, any severity, as errors |
| Licences | `.github/dependencies/check.mjs`, with the allowed list and the approved exceptions in `licences.json` beside it |
| No provider packages in the kernel and language projects | `tests/AgentOS.ArchitectureTests`, since ADR-0017 |
| No outbound calls | `scripts/release/verify-no-outbound.sh` in the release workflow |

- **Restoring needs NuGet's vulnerability data.** If NuGet cannot be reached, the audit fails rather than passes.
- **Lock files list the six platforms `aos` is released for.** A lock file is only valid for the platforms it names.
- **The single-file analyzer is off.** It adds a build tool in whatever version the running SDK has, which no lock file can hold. The release runs the published binary on every platform.
- **`spikes/` is outside the rules.** Its projects are experiments that nothing ships or builds in CI.

## Consequences

- The owner approves each new package, for now. This can slow work down, and can be handed to named reviewers later.
- Exact versions mean security updates are planned upgrades, not automatic ones.
- Lock files change the restore step, which ADR-0058 already treats as a separate declared command.
- The built-in audit finds only published vulnerabilities, not a new malicious package. A second scanner is added if it proves to miss things.
- A newly published vulnerability can fail CI on a pull request that changed no package.
- Packages used only by tests follow the same rules. One of them, xunit.abstractions 2.0.3, gives its licence as a link rather than a name, so a person must check it. It is recorded as an exception.
- Applications built on AgentOS are advised to follow the same rules for their own .NET code; AgentOS does not enforce it. AOL itself takes no NuGet packages.

**Reversibility: easy.** The rules live in build and CI files, and no product code depends on them.
