# 0041 — Artifact references pin a version by content hash; consumers record what they read

| Field | Value |
|---|---|
| Status | Accepted (2026-12-17). Built in part; see Built below |
| Date | 2026-12-17 |
| Affects | Domain Model DM-10 (§7.4); AOL §4.6 and §4.4 (`x.output` is `Ref<A>`); Runtime §8.2 (Artifact interface); MVP milestone M2 (`Ref<A>` deliverable) |
| Builds on | [ADR-0009](0009-immutable-content-addressed-artifacts.md) (immutable, content-addressed versions; references pin a version or resolve a selector at read time) |

## Context

ADR-0009 fixes the model: artifact versions are immutable, content is addressed by hash, and consumers receive a reference, not a copy. The AOL language already types `x.output` as `Ref<A>` (AOL §4.4).

The runtime does not do this yet. `PublishArtifact` stores a content string with the work item, the artifact type and the offering that produced it. There is no version number and no hash. A consumer receives the content as text in its input (`WorkStep.InputText`), so nothing records which version the consumer read. A revision after a failed gate would overwrite the record the gate evaluated. ADR-0009 requires that a verdict always describe content that still exists, and the current shape cannot guarantee that.

ADR-0009 leaves several things open, which this record decides: the reference's shape, how versions are numbered, where the hash is checked, when a reference is resolved, and how a consumer's read is recorded.

## Decision

1. **A reference names a version.** `Ref<A>` resolves to an `ArtifactRef(Execution, WorkItem, ArtifactType, Version, ContentHash)`. The version is a positive integer, counted per execution and work item, starting at 1. The hash is SHA-256 over the UTF-8 content.
2. **Versions are appended, never edited.** A revision (a gate's `revise` step, ADR-0032) publishes version n+1 of the same work item's artifact. Version n stays readable, and its gate verdict keeps describing it.
3. **The hash is verified on every read.** A read that finds content whose hash differs from the reference fails with an integrity error and is recorded. The content is not returned.
4. **Pinned at assignment, resolved at start.** When a work item begins its step, each `Ref<A>` input is resolved to a concrete `ArtifactRef` and written to the step journal. A resumed run reads the same versions. A selector such as `Latest<A>` (AOL §4.4) is resolved at that moment and the result is recorded, as ADR-0009 requires.
5. **Consumers see only accepted versions.** A version is offered as an input only when it has no gate, or its gate has passed. This follows ADR-0009 rule 6. Today every published version has already passed the citation gate, so the rule is satisfied by construction. The status field is recorded for the gates that will run later.
6. **Every model call records its inputs.** The model call journal stores the `ArtifactRef`s it read, so the provenance of each output can be traced from the output to the versions that produced its input.
7. **Storage.** A new kernel table holds artifact versions keyed by execution, work item and version. The content stays in the table for now, since the MVP has no content store. A later content store can move the content behind the same hash.
8. **Scope.** References do not cross executions in this step. Access labels (ADR-0009 rule 5) and declassification are deferred until the label model exists.

## Alternatives considered

- **Keep one artifact per work item and overwrite on revision.** Simple, but a gate verdict could describe content that no longer exists. Rejected by ADR-0009.
- **Resolve references at read time only.** Easier, but a resumed run could read a newer version than the one its earlier steps used. Rejected: references pin at start.
- **Store content in a separate blob store now.** Cleaner at scale, but it adds a second store before any consumer needs it. Deferred to a later step, behind the same hash.

## Consequences

- A migration adds the version table and a version column reference in the journals.
- `PublishArtifact` becomes a versioned publish. Its event carries the version and the hash.
- Revisions are visible in the trace as new versions, so a reviewer can compare them.
- Storage grows with each revision. Retention is out of scope here.
- Cross-execution references are not possible yet, so the Context OS sharing features wait.

## Decisions taken on acceptance

1. **Revisions are allowed for every work item.** A publish names its version, and the kernel accepts only the next number in sequence. The gate's revise step does not publish; see Built.
2. **No cross-execution pinning.** An execution may pin only versions it produced or was given.
3. **The hash algorithm is SHA-256,** recorded in the reference by the field name `ContentHash` and by the fixed algorithm in the kernel. A change of algorithm needs its own record.

## Built

- **Versions and hashes.** `PublishArtifact` takes a version (default 1). A version that already exists is refused with `artifact-exists`; one that skips a number is refused with `artifact-version-out-of-order`. The kernel stores each version's SHA-256 (lowercase hex over the UTF-8 content).
- **Hash checks on read.** The runner verifies a version's hash before using it as an input. A mismatch is recorded as an `Artifact.IntegrityFailed` event, which the kernel accepts only when the stored content really fails its hash, and the execution then fails. The step does not run.
- **Pinning in the step journal.** `BeginStep` carries the versions the step reads. Admission refuses a pin that is not a published version with the stated hash (`input-mismatch`). A step that already began reads its pinned versions on a resumed run, not the latest, so a revision published in between does not change what the step reads. Migration `0016_step_inputs.sql` adds the pins to the step table.
- **Model calls record what they read.** `BeginModelCall` carries the versions it reads. Admission refuses a read of a version that is not published with the stated hash (`input-mismatch`). The journal keeps the inputs, so a trace can show what each call read.
- **Storage.** Migration `0012_artifact_versions.sql` adds the version and hash to the artifact table, moves its key to include the version, backfills hashes of existing rows, and adds an inputs column to model calls.
- **Tests.** Kernel: versions, ordering, duplicates, input checks, hash verification. PostgreSQL: versions, hashes and inputs survive a reopen. Runtime: the Market Brief run records that `compose` read `gather` version 1 with its hash.

### Not built

- **The quality status of a version.** No `Unevaluated` or `Failed` state exists yet. Every published version has already passed the citation gate, so the rule holds by construction.
- **Selectors such as `Latest<A>`.** Only explicit versions are supported.
- **Revisions publish no versions.** The citation gate revises a failed draft before anything is published, so Market Brief still produces only version 1. The mechanism for version 2 exists and is tested, but nothing uses it yet. Publishing failed drafts as versions would change the gate's flow and is a separate decision.

## Open questions for review

1. **Are revisions allowed for every work item, or only for items with a gate?** Proposed: every work item, since a revision needs no gate. Only the gate's `revise` step creates one.
2. **Should an execution be able to pin a version it did not read itself?** Proposed: no. A reference must come from a version the execution produced or was given.
3. **Where does the hash algorithm get recorded?** Proposed: in the reference, so a future change of algorithm can be told apart.
