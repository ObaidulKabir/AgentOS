# 0060 — Send model images inline, journal only their metadata, and reserve tokens before the call

| Field | Value |
|---|---|
| Status | Proposed — waiting for the product owner to accept this ADR. Not built |
| Date | 2026-12-27 |
| Affects | AOS-REQ-IMAGE-INPUT; the inference gateway, model-call journal and budget admission |
| Builds on | AOS-ADR-BUDGET, [ADR-0014](0014-durable-steps-journal-and-reconciliation.md), [ADR-0041](0041-artifact-references-and-versions.md), [ADR-0049](0049-anthropic-messages-adapter.md) |
| DevWeave | AOS-ADR-0060-IMAGE-INPUT, approved revision 2 |
| Reversibility | Costly |

## Context

AOS-REQ-IMAGE-INPUT asks for a model to read an image. Model calls carry text only today, including in the recorded inference gateway.

1. The full image leaves Agent OS for the model provider. Images can hold personal data and must follow the data classification rules.
2. The budget must reserve tokens for the image before sending the call (AOS-ADR-BUDGET). The provider reports actual usage after the call.
3. The journal records each model call once and complete, without large binary contents ([ADR-0014](0014-durable-steps-journal-and-reconciliation.md)).
4. Artifact versions are pinned by content hash, and model calls record the versions they read ([ADR-0041](0041-artifact-references-and-versions.md)).
5. The gateways support different formats and limits. A model that does not take images must be refused before any request is sent.

## Decision

Choose **A: image bytes inline in the request**. Send the image's bytes in a format the selected model accepts. The journal records only the image's hash, size and media type. The budget reserves tokens from the image's size before the call, then records the provider's reported count. Refuse links to images in this version. A base64 data URI in a provider's request field carries the bytes inline; it is not a link for the provider to fetch.

## Options considered

### A. Image bytes inline in the request

- **Pros:** The provider receives only the bytes we send. Works with private storage, with no public link. Nothing expires, so a replayed call has the same input.
- **Cons:** Requests are large, so a size limit is needed. The image passes through our memory. Each adapter encodes it in its own way.

### B. A link the provider fetches

- **Pros:** Requests stay small. The provider fetches only what it needs.
- **Cons:** Needs a public or signed link, which exposes stored data. A link can expire before a retry. We cannot see what the provider keeps.

### C. Describe the image with a model first, then send text

- **Pros:** No change to the gateway or the budget path. Works with every model, including text-only ones.
- **Cons:** Loses layout, charts and fine detail. Two model calls cost more, and quality depends on the first.

### D. Text only, no image input

- **Pros:** No new data leaves the system. Nothing to build or test.
- **Cons:** Screenshot and scan applications cannot be built. Each application would need its own workaround.

## Weighted criteria

| Criterion | Weight |
|---|---:|
| Privacy: what leaves the system | 5 |
| Works with private storage | 4 |
| Journal size and replay | 4 |
| Cost known before the call | 3 |
| Keeps the detail of the image | 3 |
| Time to ship | 2 |

## Consequences

- Each image goes to the model provider in full. The owner must accept that, and images that hold personal data must be classified as such.
- Requests grow with the image, so the deployment sets a size limit to protect memory and cost.
- A resumed execution with no recorded answer sends the image again, so the artifact must still exist. How long to retain it remains open.
- The gateway port changes to carry image parts. Every adapter, the recorded gateway and the test doubles must handle them.
- Refusing an image for a model that does not support images gives the owner an error instead of silently dropping the image.
- Links (option B) remain a later option behind the same port if private storage can serve short-lived links.
- The reservation is an upper bound until the provider's real count is known, so some budget may be held but not spent.
- The approved DevWeave text left provider checks and the initial provider choice open before acceptance. The findings and proposed first providers are below.

## Published provider rules

These are documentation checks, not live API tests. They cover native Anthropic Messages and the concrete Chat Completions backends named in the [runtime design](../03-runtime.md). The OpenAI-compatible adapter can point at other backends; compatibility alone establishes neither image support nor a limit.

### Anthropic — Claude Messages API

Checked 2026-12-27: [Vision: image limits and costs](https://platform.claude.com/docs/en/build-with-claude/vision#image-limits-and-costs) and [Create a Message](https://platform.claude.com/docs/en/api/messages/create).

- **Formats and encoding:** JPEG, PNG, GIF and WebP in a base64 `image` block with its MIME type. For animation, Claude uses only the first frame.
- **Size and count:** On the first-party Claude API, 10 MB per image **after base64 encoding** and 128 MB per request. Up to 100 images for models with a 200k-token context window, or 600 otherwise, subject to payload and context limits. The ordinary maximum is 8,000 × 8,000 pixels; above 20 image blocks a stricter dimension limit applies. The guide recommends no more than 3,000 pixels per side to stay under that stricter limit across platforms.
- **Tokens:** Claude resizes to the model tier's long-edge and visual-token limits, then counts 28 × 28 pixel patches, rounding up separately along each axis: `ceil(width / 28) × ceil(height / 28)`. The Messages response reports request usage; a separate per-image usage field was not found in the response schema.

### OpenAI — Chat Completions API

Checked 2026-12-27: [Images and vision](https://developers.openai.com/api/docs/guides/images-vision#image-input-requirements) and [Create chat completion](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create).

- **Formats and encoding:** PNG, JPEG, WebP and non-animated GIF. Chat Completions takes inline base64 in `image_url.url` as a data URI.
- **Size and count:** The vision guide lists up to 512 MB total payload and 1,500 images per request. A separate byte limit per image was not found on these pages. Model, detail and context limits also apply. For patch-based inputs the API rejects an individual image above 30,000 patches after model-specific resizing.
- **Tokens:** Rules depend on the model and `detail`. Patch-based models resize according to model and detail rules, count 32 × 32 pixel patches, then apply the model multiplier and round up. Tile-based models charge a fixed base at low detail and add a model-specific charge for each 512 × 512 tile at high or auto detail, after the documented resizing. Chat Completions reports `usage.prompt_tokens`; `prompt_tokens_details.image_tokens` is optional.

### Other OpenAI-compatible backends

- **OpenRouter — checked 2026-12-27.** The [Chat Completions schema](https://openrouter.ai/docs/api_reference/overview) accepts inline base64 in `image_url.url`. The [image-input guide](https://openrouter.ai/docs/guides/overview/multimodal/image-understanding) lists PNG, JPEG, WebP and GIF, and says image count varies by model and upstream provider. No common synchronous Chat Completions byte cap or image-token formula was found. [Usage accounting](https://openrouter.ai/docs/guides/guides/usage-accounting) reports prompt tokens using the model's native tokenizer; it does not prescribe one image-token formula across upstreams.
- **Azure OpenAI — checked 2026-12-27.** The [vision-enabled chat guide](https://learn.microsoft.com/en-us/azure/ai-services/openai/how-to/gpt-with-vision) lists JPEG, PNG, GIF (first frame) and WebP, with inline base64 supported. It lists a 20 MB per-image limit and 10 images per chat request; no overall byte cap was found there. It describes low detail as a 512 × 512 view and high detail as that view plus 512 × 512 segments with a higher token cost per segment. The guide shows prompt usage and a model-specific pricing example, not a single image-token formula that applies to all deployments.
- **Ollama — checked 2026-12-27.** The [OpenAI compatibility guide](https://docs.ollama.com/api/openai-compatibility) demonstrates inline base64 PNG on `/v1/chat/completions`. A complete format list, byte or image-count cap, and model-independent image-token rule were not found for that endpoint. The [native vision guide](https://docs.ollama.com/capabilities/vision) describes a different endpoint; its examples do not establish limits for Chat Completions.
- **vLLM — checked 2026-12-27.** The [multimodal input guide](https://docs.vllm.ai/en/latest/features/multimodal_inputs/) shows inline base64 JPEG in Chat Completions, documents JPEG, PNG and WebP for its TorchCodec backend with a Pillow fallback, and shows the image-count limit set by the server's `limit-mm-per-prompt` setting. A single supported-format list covering every processor, deployment-independent byte cap, and image-token rule were not found.

### First providers

Start with **vision-capable models on the first-party Anthropic Messages and OpenAI Chat Completions APIs**. Both publish inline encoding, accepted media, limits and model-specific token rules. Use the image dimensions and the selected model's processing rules to estimate the pre-call upper bound; byte length limits the request and is not a token formula. For settlement, distinguish reported request usage from any optional image-only breakdown.

Leave Azure OpenAI, OpenRouter, Ollama, vLLM and other compatible endpoints out of the first implementation until the specific offering's limits and accounting are confirmed. An API's support for remote URLs or provider-side file references does not enable them in Agent OS.

## Confirmation tests

These are confirmation tests for the future implementation, not changes made by this ADR:

1. Send a known image through the recorded gateway. Check that the request carries the bytes and that the journal holds only the image's hash, size and media type.
2. Refuse an image given as a link.
3. Refuse an image for a model that does not accept images and verify no request was sent.
