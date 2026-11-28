# 0032 — Remediation feedback is structured and delivered as untrusted data

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-11-28 |
| Affects | Resource & Quality RQ-10 (§10.2); applies ADR-0013 |

## Context

When a gate fails, the producer receives feedback for a revision. That feedback is derived from the producer's own output, which is untrusted runtime data, and from evaluator rationales produced by a model reading that data. If feedback were inserted as instructions, content that passed through the evaluator could steer the producer.

## Decision

1. Revision feedback is **structured**: failed criteria, thresholds and scores, short evidence excerpts and the evaluator's rationale.
2. It is delivered to the producer as a **delimited, untrusted data segment** in its next frame, with provenance (ADR-0013).
3. The trusted part of a revision request is a fixed OS instruction (for example "revise to satisfy the failed criteria listed below").
4. Remediation steps (`revise`, `retry`, `escalate model`, `reassign`, `request human review`, `request waiver`, `fail`) form a bounded sequence with attempt limits, and each reserves its own budget when it starts.

## Alternatives considered

- **Free-text feedback as instructions.** More natural for models, but opens an injection path through the evaluator.
- **No feedback (retry only).** Safe, but wastes attempts that targeted feedback would fix.

## Consequences

- Revision prompts are uniform across applications, which makes remediation behaviour comparable and measurable.
- Evaluator rationales must be concise enough to fit into the producer's frame budget.
