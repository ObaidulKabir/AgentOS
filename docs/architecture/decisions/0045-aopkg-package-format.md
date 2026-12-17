# 0045 — An `.aopkg` is a deterministic archive of the canonical CSM, its sources and a lock of content hashes; a host checks it, then runs it from the CSM

| Field | Value |
|---|---|
| Status | Proposed (2026-12-17). Not built |
| Date | 2026-12-17 |
| Affects | Charter §7.2 (application packaging); Domain Model §2.5 (pinned references), §3.2 (ApplicationVersion); AOL §3.1 (packages and `package.lock`), §11.1 stage 7 (Package), Q11 (signing); CLI `aos build`, `aos run`; MVP Definition of Done item 1 |
| Builds on | [ADR-0002](0002-immutable-definitions-and-version-pinning.md) (immutable definitions, pinned versions), [ADR-0011](0011-canonical-specification-model.md) (canonical CSM serialization), [ADR-0017](0017-ports-and-postgresql-first-mvp.md) (ports) |
| Work item | DevWeave `AOS-W-AOPKG-PACKAGE` (requirement `AOS-REQ-AOPKG-PACKAGE`): AC-1 building Market Brief produces a package whose lock pins every dependency; AC-2 running the package runs the same plan as the source; AC-3 an altered package is refused before anything runs, with the reason |

## Context

The charter names `.aopkg` as the application package. A package carries the specification, its dependencies and later its extensions, and must support versioning, reproducibility and portability (Charter §7.2). The AOL spec makes a package the unit of versioning: a `package.aol` manifest names it, and `package.lock` pins exact versions and content hashes, so builds use only the lock (AOL §3.1). A range is resolved when the package is built, so execution never sees one (Domain Model §2.5). The CSM serializes to canonical JSON, so equal specifications give identical bytes (ADR-0011). Signing is open (AOL Q11).

Today `aos build` writes the canonical CSM as JSON and nothing else. Five facts shape the decisions below:

- The lexer knows `package`, `version` and `edition`, but the parser has no manifest, and no language edition or CSM schema version exists in code.
- Nothing reads canonical CSM back: it is written, never parsed.
- An import such as `import std.tools.web.Search` is a name the checker accepts. Its implementation is bound at deployment by the tools file. There is no package registry, so an application has no package dependencies to resolve.
- Tools, providers, offerings and quality files describe an environment, not an application.
- Extensions need the T1 sandbox, which waits for its security review.

## Decision

1. **A package is a ZIP archive with fixed entries.** It holds `package.json` (the manifest), `package.lock` (the lock), `csm.json` (the canonical CSM, ADR-0011) and `sources/<module>.aol` (the AOL the CSM was built from). `extensions/` is reserved for sandboxed extension binaries and stays empty until the T1 sandbox exists. Any other entry makes the package invalid.
2. **Its bytes are deterministic.** Entries are written in name order, with a fixed timestamp and fixed compression settings. The same sources built by the same compiler give the same package bytes, so reproducibility can be checked by comparing hashes.
3. **The manifest names the package.** It records the name (the module name), the version, the edition and the entry application. Until `package.aol` is parsed, the version comes from `aos build --version`, defaulting to `0.0.0-dev`, and the edition is the compiler's.
4. **The lock pins everything the package depends on.**
   - It pins the compiler's version and the CSM schema version, `csm/1`, introduced by this decision.
   - It pins the SHA-256 of every other entry.
   - It pins package dependencies. There are none yet, since no registry exists. When one does, each will be pinned by version and content hash.
   - It records each import the application names, with how it resolves. Today every import is an environment binding, supplied at deployment by the tools file. The lock records that as such, never as a pinned version it does not have.
   - A package's identity is the SHA-256 of its lock.
5. **A host checks a package before it opens it.** The entries must be exactly those the lock names, each entry's hash must match, and `csm.json` must read as `csm/1`. On any mismatch the package is refused before anything runs, naming the entry and the reason (AC-3). Hashes detect an altered package, not one whose lock was rewritten to match. Signing stays open (AOL Q11).
6. **A host runs a package from its CSM.** `aos run --local` accepts a `.aopkg`. After the check, the runtime reads the application from `csm.json`, not from the sources. A host therefore needs no compiler, and the CSM stays the single source of truth (Charter §6.3). This needs a CSM reader, the inverse of the canonical serializer, kept honest by a round-trip test. The sources are carried for provenance and formatting only.
7. **The CLI.** `aos build <file.aol>` writes `<module>.aopkg`, or the path given by `-o`. `aos build --csm` keeps today's output, the canonical CSM JSON, for tools. `aos run --local` takes either an `.aol` file or a `.aopkg`.
8. **Environment inputs are never packaged.** Tools, providers, offerings and quality files stay deployment inputs, because deployment re-validates the application against its environment (Domain Model §3.4). A package runs in different environments unchanged.

## Alternatives considered

- **One canonical JSON document instead of an archive.** Simpler, but it leaves no room for extension binaries or derived artifacts without changing the format.
- **Recompile the sources on every run and compare the CSM hash.** It reuses the compiler and needs no CSM reader. But it ties every host to the compiler and makes the sources, not the CSM, the truth.
- **A NuGet or OPC package.** Existing tooling, but heavier, with no benefit until a package registry exists.

## Consequences

- `aos build` writes a package by default. Callers that want only the CSM use `--csm`.
- The CSM gains a reader and a schema version. A change to the CSM's shape now means a new schema version, which the reader can refuse or migrate.
- A package is checked on every open, so a host refuses one that changed after it was built.
- Signing, a registry and extension binaries extend the format later without changing its layout.

## Open questions for review

1. Should `aos build` write a package by default, with `--csm` for the old output? Proposed: yes.
2. Until `package.aol` is parsed, does the version come from `aos build --version`, defaulting to `0.0.0-dev`? Proposed: yes.
3. Should a host run the package from its CSM through a new reader, or recompile the sources and compare hashes? Proposed: run from the CSM.
4. Should the sources be packaged at all? Proposed: yes, for provenance and formatting, never for running.
