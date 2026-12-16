# 0038 — Model offerings come from pluggable sources through one local projection

| Field | Value |
|---|---|
| Status | Accepted (2026-12-17). First step built; family mappings follow with the first direct-provider source |
| Date | 2026-12-17 |
| Affects | Domain Model DM-09 (§8.2); Runtime §6.2, §9.2; amends [ADR-0008](0008-modellattice-anti-corruption-layer.md) |

## Context

[ADR-0008](0008-modellattice-anti-corruption-layer.md) fixes ModelLattice as the source of model offerings. An adapter converts its contracts into local `Model` and `ModelOffering` projections, and every allocation records the projection version it used.

Selection itself does not depend on ModelLattice. `OfferingCatalog.Parse` reads a plain JSON file, and `ModelSelection.Select` works only on that file's content. ModelLattice is therefore the only source in the code today, and the only way to choose from another source is to hand-write the file.

Agent OS needs to choose from other sources as well: a model provider's own catalogue (for example OpenAI or OpenRouter), a hand-maintained list, or an internal registry. A user should be able to pick any of them without changing the runtime.

## Decision

1. **One projection, many sources.** Every source produces the same local offerings file that `OfferingCatalog.Parse` already reads. Selection, allocation, the CLI `--offerings` flag and the Runtime do not change for a new source.
2. **A source is a small adapter.** Each source implements one operation: produce a snapshot of offerings, each with the fields below, and a version string. The ModelLattice adapter becomes one implementation. It stays the only code that knows ModelLattice's contracts (ADR-0008 rule 1 still holds).
3. **Fields every offering needs.** Each offering carries:
   - `modelFamily`: the key for the independence rule (`by modelFamily`). Required.
   - `tier`: the level used by `tier >=` requirements. Required, and set by the user unless the source provides one.
   - `contextWindow`, `capabilities`: from the source, or from the user's file.
   - `provider`, `apiBaseUrl`, `modelId`, `apiKeyEnv`: the connection, as now.
   - `usdPerMillionInputTokens`, `usdPerMillionOutputTokens`: optional, used for price-based selection and budgets.
4. **Tiers stay the user's decision.** No source is trusted to set tiers. ModelLattice publishes none. Where a source gives no tier, the user's selection file supplies it.
5. **Family is required, and a source must map it.** Sources that do not publish a developer or family identifier (a direct OpenAI or OpenRouter list, for example) use a user-supplied family mapping in the selection file. An offering with no family cannot be used in a mandatory gate, and selection says so rather than guessing.
6. **Selection names its source.** Each projection records its source name and version, next to the version it already records (ADR-0008 rule 3). `Allocation.Made` carries both.
7. **The selection file is the single user input.** It names offerings, tiers, optional family mappings and the key variable per provider. Its source is chosen on the command line, for example `aos offerings pull --source modellattice` or `--source file`.

### First step

- Extract the existing ModelLattice pull behind the source interface, with no behaviour change.
- Add a file source: a plain offerings file, with tiers and families written by the user. This lets any model be used without a remote catalogue.
- Add a family mapping to the selection file, so direct-provider lists can satisfy the independence rule.

OpenAI and OpenRouter direct sources can follow when a user needs them. Each is one adapter.

## Alternatives considered

- **Keep ModelLattice as the only source and tell users to edit files by hand.** Works now, but every new model needs a hand-edited file, and the independence rule breaks silently when a family is missing.
- **Let every source set tiers and families.** Gives the best answers only where a source is accurate. Tiers are a judgement about this application, so they stay with the user.
- **Make selection call each provider directly at run time.** Adds network calls and credentials to the execution path, and loses the recorded projection version that makes an allocation explainable later.

## Consequences

- New sources are cheap to add and cannot change the selection rules.
- The projection gains a source name and a family mapping, so the file format changes. The parser must accept both old and new files.
- Each source needs its own tests against recorded responses. This keeps the default test suite offline.
- ADR-0008's rules still hold for ModelLattice. This ADR only adds sources next to it.

## Decisions taken on acceptance

1. **Snapshots are cached.** A source writes its snapshot to a file, and each allocation records that file's version. Nothing is fetched at allocation time.
2. **Family mappings live in the selection file.** This is not built yet. It arrives with the first direct-provider source, because ModelLattice already supplies a family.
3. **Next source after the file source:** not decided. Each direct provider is one adapter; the order follows user need.

## Built in the first step

- `IOfferingSource` with two sources: `ModelLatticeSource` (the existing adapter, behaviour unchanged) and `FileOfferingSource` (checks a hand-written offerings file, keeps its connections).
- `aos offerings pull --source modellattice|file`. ModelLattice remains the default, and `--from` is refused with the file source.
- The source name is recorded before the version, as `modellattice@...` or `file@...`. A file that already carries a source name is not prefixed twice.
- Tests: 392 across all nine test projects, including the new file-source tests.
