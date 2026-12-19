# 0049 — Second inference adapter speaks Anthropic Messages

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-12-18 |
| Affects | Runtime §9.2 (Inference Gateway adapters); Resource & Quality Q11 |
| Builds on | [ADR-0015](0015-capability-mediated-aee-and-gateways.md), [ADR-0048](0048-transport-fallback-chain.md) |
| Work item | DevWeave `AOS-W-SECOND-PROVIDER-ADAPTER` (requirement `AOS-REQ-SECOND-PROVIDER-FALLBACK`, adapter half) |

## Context

Runtime §16 and `AOS-REQ-SECOND-PROVIDER-FALLBACK` require at least two provider adapters behind `IInferenceGateway`. The first adapter is OpenAI Chat Completions (`OpenAiCompatibleInferenceGateway`). ModelLattice lists native Anthropic and Gemini offerings that that adapter cannot reach. The work item chooses which second native API to build first when the claim starts.

## Decision

1. **The second adapter is Anthropic Messages.** `AnthropicMessagesInferenceGateway` calls `{apiBaseUrl}/messages` with `x-api-key` and `anthropic-version: 2023-06-01`. Plain completions use top-level `system` plus one user message; tool turns map Agent OS `tool_calls` / tool messages onto Anthropic `tool_use` / `tool_result` content blocks.
2. **The providers file names the adapter.** Each offering may set `"adapter": "openai-compatible"` (default) or `"anthropic-messages"`. The key still comes only from the named environment variable; the file never holds a key (ADR-0015).
3. **Hosts route by offering.** `RoutedInferenceGateway.ForConnections` splits connections onto the matching adapter and exposes one `IInferenceGateway`, so fallback (ADR-0048) and the agent loop stay adapter-agnostic.
4. **Cost uses Anthropic's token fields.** When a price is configured, cost is `(input_tokens * inputPrice + output_tokens * outputPrice) / 1e6`. Missing usage yields no cost, same as the OpenAI-compatible adapter.

## Alternatives considered

- **Gemini first.** Deferred: Anthropic's catalog coverage and Messages shape were chosen when the claim started; Gemini remains a later adapter.
- **Infer the adapter from the host name.** Rejected: a proxy or self-hosted Anthropic-compatible base would be mis-routed; an explicit field is stable and reviewable in the providers file.
- **Separate CLI flags per adapter.** Rejected: one `--providers` file already maps offerings; routing inside the gateway keeps hosts thin.

## Consequences

- Offerings that need Anthropic set `adapter` to `anthropic-messages` and point `apiBaseUrl` at `https://api.anthropic.com/v1` (or a compatible base).
- Gemini and further native APIs each become another adapter kind and router branch.
- Transport-failure classification matches the OpenAI adapter so ADR-0048 fallback works across adapters.
