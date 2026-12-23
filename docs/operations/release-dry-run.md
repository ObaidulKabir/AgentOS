# Release dry run

Before pushing a real version tag (`vX.Y.Z`), you can run the entire release workflow (`.github/workflows/release.yml`) in **dry-run mode** to build every channel, generate SHA-256 checksums and CycloneDX SBOMs, and verify clean-machine installs on Windows, Linux, and macOS — without publishing anything to NuGet, GitHub Releases, or GitHub Container Registry (GHCR).

## How to run a dry run

### Via GitHub CLI

```bash
gh workflow run release.yml --ref master -f version=0.1.0-dryrun
```

### Via GitHub Actions UI

1. Open **Actions → Release** in the repository.
2. Click **Run workflow**.
3. Select the branch to test and enter a version such as `0.1.0-dryrun`.
4. Click **Run workflow**.

## What a dry run builds and checks

1. **`build-tool`:** packs `AgentOS.Cli.<version>.nupkg`, SHA-256 checksum, CycloneDX SBOM, and keyless Cosign bundle, and uploads them as workflow artifact `tool-package`.
2. **`build-binaries`:** publishes self-contained single-file `aos` archives for all 6 targets (`win-x64`, `win-arm64`, `osx-arm64`, `osx-x64`, `linux-x64`, `linux-arm64`) with SHA-256 checksums, CycloneDX SBOMs, and keyless Cosign bundles, uploaded as `binary-<rid>`. Linux runners package both macOS targets using .NET's built-in ad hoc signing; the Apple Silicon runner is reserved for native verification. If a target fails to start, separate matrix jobs can still finish and upload their artifacts. (Windows Authenticode signing is skipped and reported when `WINDOWS_SIGNING_CERT_PFX` is not configured.)
3. **`build-image`:** builds `Dockerfile` locally into `agentos-api-<version>.tar` (never logs in to or pushes to GHCR), generates its SHA-256 checksum and CycloneDX SBOM, and uploads `server-image-meta`.
4. **Clean-runner install checks:**
   - `verify-tool` (`ubuntu-latest`): verifies checksum, installs `AgentOS.Cli` from the `.nupkg`, checks `aos --version`, and runs `infra/smoke/summarize.aol` to `Execution.Completed`.
   - `verify-binary-and-no-outbound` (`ubuntu-latest`): verifies checksum + Cosign signature, checks `aos --version`, and runs `scripts/release/verify-no-outbound.sh` (`strace` + `--network none`).
   - `verify-binary-windows` (`windows-latest`): verifies checksum, extracts `aos.exe`, checks `--version`, and runs `infra/smoke/summarize.aol` to `Execution.Completed`.
   - `verify-binary-macos` (`macos-latest`, Apple Silicon): verifies the `osx-arm64` checksum, extracts `aos`, checks its ad hoc signature and version, and runs `infra/smoke/summarize.aol` natively to `Execution.Completed`.
   - `verify-image` (`ubuntu-latest`): verifies archive checksum, loads `agentos-api:local`, runs `infra/compose.yaml` + `infra/compose.smoke.yaml` (`/health/ready`, `/health/live`, `migrate`, `Execution.Completed`), and runs `scripts/release/verify-image-offline.sh`.
5. **Publishing is guaranteed skipped:** the `publish` job requires `github.event_name == 'push' && startsWith(github.ref, 'refs/tags/v') && needs.prepare.outputs.should_publish == 'true'`, so a `workflow_dispatch` dry run can never push to NuGet, create a GitHub Release, or push a GHCR tag.

## First dry-run record

- **Date:** 2026-12-22
- **Version tested:** `0.1.0-dryrun`
- **Local verification:**
  - Packed `AgentOS.Cli.0.1.0-dryrun.nupkg` + SHA-256, installed into a clean tool path, verified `aos --version` → `0.1.0-dryrun`, and ran `infra/smoke/summarize.aol` → `Execution.Completed`.
  - Published self-contained `win-x64` (`aos.exe`) and `linux-x64` (`aos`), verified SHA-256 checksums, `--version` → `0.1.0-dryrun`, and ran `infra/smoke/summarize.aol` to `Execution.Completed` (including `--network none` on Linux).
  - Built `Dockerfile` as `agentos-api:local`, exported archive tarball + SHA-256, reloaded via `docker load`, and verified `infra/compose.yaml` + `infra/compose.smoke.yaml` (`migrate`, `/health/ready`, `/health/live`, `smoke: completed`).
- **CI workflow check:** ready to trigger via `gh workflow run release.yml --ref <branch> -f version=0.1.0-dryrun` once merged or pushed to a branch with `workflow_dispatch`.
