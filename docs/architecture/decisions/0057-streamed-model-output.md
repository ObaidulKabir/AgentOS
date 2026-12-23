# 0057 — A client sees a model's answer as it is written, through a live side channel that is never journaled

| Field | Value |
|---|---|
| Status | Accepted (2026-12-24, DevWeave `AOS-ADR-0057-STREAMED-OUTPUT`). First slice built (`AOS-W-STREAM-RELAY-AND-LOOP`): see *First slice* below. The event-stream opt-in and real provider streaming are not built yet |
| Date | 2026-12-24 |
| Affects | Runtime §9 (inference gateway); the Event API (`/v1/executions/{id}/events/stream`); the .NET client SDK; `aos` |
| Builds on | [ADR-0003](0003-execution-consistency-and-single-owner.md) (revision is the event sequence), [ADR-0013](0013-typed-instructions-and-untrusted-data.md) (model output is untrusted data), [ADR-0014](0014-durable-steps-journal-and-reconciliation.md) (a model call is journaled once), [ADR-0016](0016-event-delivery-guarantees.md) (event delivery and replay), [ADR-0039](0039-tool-gateway-and-capability-invocation.md) (tool turns), [ADR-0048](0048-transport-fallback-chain.md) (failed calls and fallback), [ADR-0049](0049-anthropic-messages-adapter.md) (Anthropic adapter) |
| Requirement | `AOS-REQ-STREAMED-MODEL-OUTPUT` (approved in DevWeave on 2026-12-23), from the owner's gap analysis of 2026-12-22 for interactive applications such as a console coding assistant |

## Context

A person working with an interactive application wants to see the model's answer as it is written. AgentOS cannot show that today:

- The adapters for OpenAI-compatible providers and Anthropic Messages wait for the whole reply before returning it.
- The event stream reports what happened, a step or a model call. It does not report text as it is written.

So a client waits, sometimes for a minute, with nothing to show.

The journal must not change for this. A model call is journaled once, complete (ADR-0014), and only a complete answer is published or used. A partial answer is never evidence of anything. Each event advances the execution's revision (ADR-0003), and a command must name the revision it expects, so writing many small events would make concurrent commands conflict.

## Decision

1. **Parts travel on a live side channel, never in the journal.** A *part* is a piece of the model's text as the provider writes it. Parts are shown to readers and are never admitted, journaled, published or used as state. The complete answer is still journaled once, by `CompleteModelCall`, exactly as today. The journal, the event log, revisions and replay (ADR-0016) are unchanged.

2. **Adapters gain a streaming form with a safe default.** `IInferenceGateway` gains streaming forms of its two calls, which report each part to a callback and still return the complete response. Their default implementation calls the existing method and reports the whole text as one part, so an adapter that cannot stream keeps working, and its readers receive the text once, at the end (AC-4). The OpenAI-compatible and Anthropic adapters stream first. The recorded and scripted gateways use the default, and tests can make them stream.

3. **What streams.** An agent's own model calls stream, on both the plain path and the turn path. The quality engine's judge calls do not, and neither do tool-call arguments: only text content.

4. **One port, two implementations.** The loop hands parts to a port, `IModelOutputRelay`. It is keyed by execution, work item and model call, and readers subscribe to it by execution.
   - The first implementation works inside one host. It keeps the text written so far for each open call, so a reader who joins mid-answer first gets that text, then the rest live.
   - A later implementation relays parts between hosts, using PostgreSQL notifications, behind the same port. Neither the core nor the API changes for it.
   - Until then, a reader sees parts only from the host that runs the step. On any other host it gets the complete answer from the normal events.

5. **Parts are batched.** The loop sends the parts it has gathered about every 100 ms, or sooner once they reach a size limit. A reader then gets a few messages per second, not one per word.

6. **A broken stream is discarded.** If the provider's stream breaks before it finishes, readers get a *reset* for that call and drop what they have. Then the call fails, is retried or falls back exactly as a call that did not stream (ADR-0048), and nothing partial is journaled (AC-2). A retry streams again from the start, under the call's next attempt.

7. **Readers opt in on the existing event stream.** `/v1/executions/{id}/events/stream?output=true` interleaves parts with events on the same connection.
   - A part is sent as a server-sent event of type `output` with no `id` field. `Last-Event-ID` and `after` therefore keep counting events only, and the replay guarantees of ADR-0016 hold for events.
   - A part carries the work item, the model call, the attempt, its position within the call, and the text. A reset carries the work item, the call and the attempt.
   - A connection without `output=true` sees no change.
   - The .NET SDK exposes the option and raises parts and resets apart from events. `aos` gains a switch that prints parts as they arrive.

8. **Who sees parts.** A reader gets parts only when it may read the execution's events, by the same access check (AC-3). The text is model output: untrusted data, shown and never interpreted (ADR-0013).

9. **Delivery is at most once.** A reader that disconnects misses the parts sent meanwhile. When it reconnects, it gets the text so far for any call still open (decision 4), and the complete answer of every call that ended. Nothing depends on a reader having seen a part.

## Alternatives considered

- **Each part as an event in the execution's log (rejected).**
  - Every part would advance the revision, so concurrent commands would keep conflicting (ADR-0003).
  - One answer would add hundreds of permanent events.
  - Half-written text would be kept for good, which AC-2 rules out.
- **A short-lived parts table in PostgreSQL (not now).** It reaches every host from the first day, and a late reader can replay a call's parts. It costs many writes for each answer and needs a cleanup job. With the port of decision 4, it can be added later as another implementation if notifications are not enough.
- **A separate endpoint for parts (rejected for now).** It keeps parts fully apart from the event stream, but a client needs a second connection and must line up two streams. The opt-in of decision 7 keeps one connection, and a client that does not ask for parts sees no change.

## Consequences

- The journal, revisions, admission and replay are unchanged. Parts can never affect what an execution does.
- `IInferenceGateway` gains two streaming methods with defaults, so existing gateways and test doubles compile and behave as before.
- On a deployment with several hosts, parts reach readers only through the host that runs the step until the relay of decision 4 is built. The complete answers are unaffected.
- Holding the text so far costs memory for each open call. It is bounded by the call's output token limit and freed when the call ends.
- Clients must treat parts as a preview: the journaled answer is the one that counts.

## Questions answered before acceptance

1. **Side channel or journal.** The owner chose the side channel (decision 1) on 2026-12-24.
2. **Same connection or a separate endpoint.** The owner chose the opt-in on the existing event stream (decision 7) on 2026-12-24.

## First slice

Built under DevWeave `AOS-W-STREAM-RELAY-AND-LOOP`:

- `IInferenceGateway` has `StreamAsync` and `StreamTurnAsync`. Their default calls `CompleteAsync` or `CompleteTurnAsync` and reports the whole text once, so every existing adapter still works (AC-4). `RoutedInferenceGateway` passes streaming through to the adapter that owns the offering. Real streaming in the adapters came next, in `AOS-W-STREAM-PROVIDER-ADAPTERS` (see *Provider streaming* below).
- The port is `IModelOutputRelay` in `AgentOS.Agent` (`ModelOutputRelay.cs`). It carries `ModelOutputPart` (with the offset in the call's text), `ModelOutputReset` and `ModelOutputEnded`, each naming the execution, the work item, the call's journal key and the attempt. `InHostModelOutputRelay` keeps the text so far of each open attempt (up to 1,000,000 characters), so a reader who joins mid-answer first gets it at offset 0. Each reader has a queue of 1,024 outputs that drops the oldest; publishing never blocks.
- `ModelOutputBatcher` sends text every 100 ms, or once 2,000 characters are waiting, and at the end. Dropped without finishing, it sends a reset. A relay that throws is ignored.
- `StandardLoop` and `LocalWorkRunner` take an optional relay and clock. With a relay, an agent's plain calls and tool turns stream; gate judges do not. Without one, nothing changes. The journal and events are the same as without streaming (AC-1 and AC-2 are tested in `StreamingRunTests`).
- Not yet: `?output=true` on the event stream, the SDK and `aos` (`AOS-W-STREAM-EVENT-API`, which also checks AC-3), and a relay between hosts.

## Provider streaming

Built under DevWeave `AOS-W-STREAM-PROVIDER-ADAPTERS`:

- `OpenAiCompatibleInferenceGateway` and `AnthropicMessagesInferenceGateway` implement `StreamAsync` and `StreamTurnAsync` with `stream: true`. The OpenAI-compatible adapter also asks for usage on the last chunk (`stream_options.include_usage`). Both read the events with one small reader (`ServerSentEvents.cs`), which skips comment lines such as OpenRouter's while a model thinks.
- Each adapter puts the stream back together into the body a call without streaming gets, and then reads it with the same code as before. The answer, tool calls (their arguments arriving in parts), cost and token counts are therefore the same either way, and an answer cut off at its output limit fails as before. Only text is reported to readers; tool-call arguments are not.
- A stream that ends before its end marker, a dropped connection, an OpenRouter error chunk, or an Anthropic `overloaded_error` or `api_error` event is a transport failure, so retry and fallback are those of ADR-0048. Other Anthropic error events are not.
- A 4xx that blames streaming (not 401, 403, 404, 408 or 429) makes the adapter ask again without streaming and stop asking that offering to stream. A provider that ignores `stream` and answers with a plain body still completes, and its text is reported once.
- With headers-first reading, `HttpClient.Timeout` stops at the headers, so the adapters apply the same limit to the whole call.
- Checked against recorded provider streams in `ProviderStreamingTests`; no paid calls.

## Acceptance criteria for the build

From `AOS-REQ-STREAMED-MODEL-OUTPUT`:

- **AC-1** Given a provider that streams, when a model call runs, then a client reading the execution receives the text in parts before the call completes, and the parts joined equal the journaled response.
- **AC-2** Given a stream that breaks before the provider finishes, then nothing partial is journaled or published, and the call is retried or failed exactly as a call that did not stream.
- **AC-3** Given a caller whose access does not cover the execution, when it asks for the parts, then it receives nothing, as for the execution's events.
- **AC-4** Given a provider or adapter that does not stream, then the call still works, and the client receives the whole text once when the call completes.

Suggested slices:

1. The gateway streaming forms, the in-host relay and the loop (AC-1, AC-2 and AC-4, checked in tests with a gateway that streams).
2. The event-stream opt-in, the SDK and `aos` (AC-1 end to end, and AC-3).
3. The OpenAI-compatible and Anthropic adapters streaming for real.
4. Later, the relay between hosts.
