# Agent OS — Sales Kit

This folder holds the Agent OS sales kit (ADR-0054, `AOS-REQ-SALES-PILOT-KIT` AC-3). It is kept alongside the documentation so it stays aligned with the released software and is moved with the website documentation when the standalone website repository is published.

## Contents

| Artifact | File | Purpose |
|---|---|---|
| One-page brief | [one-page-brief.md](one-page-brief.md) | Executive and technical summary of the problem, solution, governance guarantees, and pilot path |
| Recorded Market Brief demo | [market-brief-demo-recording.cast](market-brief-demo-recording.cast) ([transcript](market-brief-demo-transcript.md)) | Playable asciinema v2 recording and readable transcript of the scripted HTTPS Market Brief demo (`infra/demo/demo.sh`) using the development identity provider only — no live keys, tokens, or personal details |
| Security questionnaire answers | [security-questionnaire.md](security-questionnaire.md) | Factual answers to standard enterprise security, privacy, deployment, and supply-chain questions |
| Architecture overview | [architecture-overview.md](architecture-overview.md) | System architecture, admission pipeline, durability, and quality-gate model for technical evaluators |
| Discovery questions | [discovery-questions.md](discovery-questions.md) | The questions for a first sales call, and the rules that turn the answers into one offer: local trial, self-hosted single region, split planes or hosted service (AC-1) |
| Pilot offer | [pilot-offer.md](pilot-offer.md) | The fixed 4–6 week pilot: what the customer provides, success criteria written first, and the final report. Price and terms are the owner's decision (AC-2) |

## Release review checklist

Review every item in this sales kit on **every release** (`vX.Y.Z`) before announcing the release:

- [ ] **One-page brief (`one-page-brief.md`):** claims match the released capabilities, supported channels (`.NET` tool, self-contained binaries, container image), and Apache-2.0 licence.
- [ ] **Recorded demo (`market-brief-demo-recording.cast` and `market-brief-demo-transcript.md`):** re-recorded or verified against the current release's `infra/compose.yaml` + `infra/compose.demo.yaml` + `infra/demo/demo.sh`; plays cleanly to `Execution.Completed`; contains zero live keys, tokens, or personal details.
- [ ] **Security questionnaire (`security-questionnaire.md`):** matches current authentication (`ADR-0046`), container posture (non-root UID), zero-telemetry guarantee, SBOM/Cosign signing, and `SECURITY.md` disclosure process; MVP limitations remain stated honestly.
- [ ] **Architecture overview (`architecture-overview.md`):** matches current runtime components, PostgreSQL major version, and supported provider/tool gateways.
- [ ] **Discovery questions (`discovery-questions.md`):** the "Available today?" column matches what the release offers (split planes, Helm, hosted service).
- [ ] **Pilot offer (`pilot-offer.md`):** no **[owner's decision]** remains in a copy sent to a customer; the final report items match what Agent OS records.
- [ ] **Consistency with operations docs:** links to [System requirements](../operations/system-requirements.md), [Settings reference](../operations/settings-reference.md), [Upgrade and rollback guide](../operations/upgrade-and-rollback.md), and [Support policy](../operations/support-policy.md) are current.
