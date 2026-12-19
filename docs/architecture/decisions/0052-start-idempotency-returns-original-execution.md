# 0052 — A repeated start key returns the original execution

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-12-18 |
| Affects | Runtime admission deduplication; REST `POST /v1/executions` |
| Builds on | [ADR-0003](0003-execution-consistency-and-single-owner.md), [ADR-0004](0004-admission-of-all-state-changes.md) |
| Work item | DevWeave `AOS-W-API-STREAM-HEADERS-AND-KEY-REPLAY` |

## Context

The REST start endpoint accepted a replay of the same tenant idempotency key with a different `executionId` as a duplicate, but the response body omitted the execution: admission looked up state by the replay's id, which did not exist. Callers (including the client SDK) could not learn which execution the key had started. The alternative is to refuse such a replay as a conflict.

Separately, `GET /v1/executions/{id}/events/stream` set status and content type but did not flush headers until the first SSE write, so a resume from the last event of a quiet running execution left proxies waiting with no response.

## Decision

1. **Return the original execution.** The idempotency record stores the execution id of the first command that used the key. A duplicate start returns that execution (status 200, `duplicate: true`), even when the request names another id. No second execution is created. Another tenant's same key remains a different record and never reveals the first tenant's execution.
2. **Flush stream headers immediately.** After authorization, the event stream calls `StartAsync` and flushes so status 200 and `text/event-stream` leave before any further event is recorded.

## Alternatives considered

- **409 Conflict when the replay's execution id differs.** Rejected: MVP client SDK AC-1 requires repeating a start with the same key to return the same execution; inventing a conflict would force every caller to remember the id themselves.
- **SSE comment padding instead of `StartAsync`.** Equivalent for proxies; `StartAsync` is the framework's intended flush and avoids a spurious comment event in the stream.

## Consequences

- Migration `0022_idempotency_execution_id` adds `execution_id` on `kernel.idempotency`.
- API tests cover quiet-stream headers and key replay with a mismatched execution id.
