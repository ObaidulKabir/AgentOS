# Release Notes

This sample shows an **outcome contract**: a check of the final result against what was asked for, made after all the work is
finished. It uses built-in checks only, so it runs without a provider, a model judge or a calibration record.

An editor selects the changes that customers will notice. A writer writes the notes from that selection.

| Contract | Judges | Compares it with | When it does not pass |
|---|---|---|---|
| `FollowsTheSelection` | The writer's draft, before it is published | The editor's selection | The writer revises once |
| `MatchesTheChanges` | The outcome, after the last work item | The original list of changes | The execution ends as `Failed`, with acceptance `Rejected` |

Both answers must fit their declared types first: the editor's is a list of changes, each with an id and a statement. That check
proves the shape of an answer, not that it is true, so the contracts are still needed.

The writer sees only the selection. If the editor invents a change, the writer follows it correctly and the first contract
passes. Only the comparison with the original list finds the mistake.

## Run it

From the repository's root:

```powershell
dotnet run --project src/AgentOS.Cli -- run --local samples/ReleaseNotes/ReleaseNotes.aol --offering writer-model --input-file samples/ReleaseNotes/run/changes.txt --turns samples/ReleaseNotes/run/recorded-turns.json --quality samples/ReleaseNotes/run/quality.json
```

The run completes. Its last lines say how the outcome stands:

```text
acceptance Accepted
outcome notes is write version 1, contract MatchesTheChanges
criterion CitesOriginal: Passed, score 1, needs >= 1
  3 of 3 factual sentences cite a valid finding id.
  - Valid finding ids: c1, c2, c3, c4
criterion Brevity: Passed, score 1, needs >= 1
  The subject is 199 characters; the limit is 600.
  - Length 199 of at most 600
fed by select version 1, read by write
```

## A result that is rejected

`run/recorded-turns-invented-change.json` holds the answers of a run in which the editor added a change, `[c5]`, that is not in
the list:

```powershell
dotnet run --project src/AgentOS.Cli -- run --local samples/ReleaseNotes/ReleaseNotes.aol --offering writer-model --input-file samples/ReleaseNotes/run/changes.txt --turns samples/ReleaseNotes/run/recorded-turns-invented-change.json --quality samples/ReleaseNotes/run/quality.json
```

Both work items finish and the writer's contract passes. The outcome does not pass, so the run ends with exit code 1. The error
stream shows the finished work, then this report:

```text
aos: acceptance Rejected
aos: outcome notes is write version 1, contract MatchesTheChanges
aos: criterion CitesOriginal: Failed, score 0.6667, needs >= 1
aos:   2 of 3 factual sentences cite a valid finding id.
aos:   - Uncited: Dark mode is available on every page [c5].
aos:   - Valid finding ids: c1, c2, c3, c4
aos: criterion Brevity: Passed, score 1, needs >= 1
aos:   The subject is 181 characters; the limit is 600.
aos:   - Length 181 of at most 600
aos: fed by select version 1, read by write
aos: cause not known: the criteria say what is wrong, not which work caused it
```

The report names the sentence that is wrong. It does not say that the editor caused it, because the check cannot know that.

## What these checks do not find

`citation-coverage` checks that every sentence cites an id from the list. It does not check that the sentence says the same as
the change with that id, or that an important change was left out. Those need a model judge with a calibration record: see the
[calibration guide](../../docs/operations/calibration.md).
