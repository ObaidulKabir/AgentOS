# 0069 — Reserve what is left of the application's money, and wait for running calls before refusing one

| Field | Value |
|---|---|
| Status | Proposed; implemented for review |
| Date | 2027-01-01 |
| Builds on | [ADR-0007](0007-hierarchical-reserve-commit-budgets.md), [ADR-0044](0044-running-a-contracts-criteria.md), [ADR-0048](0048-transport-fallback-chain.md), [ADR-0063](0063-outcome-acceptance-and-repair.md), [ADR-0067](0067-model-spend-per-assignment.md) |

## Context

A run splits the application's `money` limit into equal shares, one for each work item and each model evaluation, and every model call reserved a whole share. With `money <= 10 USD` and calls of 0.001 USD:

- One work item had a share of 10 USD, so its second call was refused after 0.001 USD.
- Two work items at the same time were refused after about 0.002 USD, because one still held 5 USD when the other asked for 5 USD again.
- A fallback after a transport failure was refused with one work item, because the failed call still held its share.

A second call is normal: it follows a tool answer, a new try for an answer of the wrong shape, or a revision.

## Decision

1. **A call reserves its share, or what is left if that is less.** What is left is the limit minus what is spent and what other calls hold. An agent's own limit (ADR-0067) can lower the reservation further.
2. **A call is short of money** when less is left than the dearest answered call of the same agent in this execution counts for, or when nothing is left. All judges are one principal, so a judge's call is compared with the calls to the same offering.
3. **A call that is short waits while another work item of the run has an open call.** That call may cost less than it holds. The waiting call reads the execution again until it fits, or until no such call is left. Then it asks for more than is left, and admission refuses it with `money-exhausted`, as before.
4. **Nobody waits for an item that has ended or that is waiting itself**, so a run cannot hang on this. A cancelled execution or a passed deadline ends the wait.
5. **The amount comes from the journal alone.** It is worked out again when another command commits first. A new host gets the same amount, and also waits for a call that the old host left open and that it has yet to resume.
6. **A call that replaces a failed one may use its money.** Admission no longer counts the reservation of the failed turn that the new turn replaces. This is what ADR-0048 point 4 describes for the time after the replacement.
7. **A reservation that was given explicitly goes to admission unmodified**, and does not wait.

The check at admission is the same otherwise. The kernel still refuses each reservation that does not fit with what is spent and reserved, on the revision it commits against. ADR-0007 does not change: money is reserved before a call and settled after it.

## Alternatives considered

- **What is left, without waiting.** Smaller, but a call could be refused for good while a running call holds money that it gives back a moment later.
- **Smaller shares.** A call without a reported cost would count for too little, and the limit could be passed without anyone seeing it.
- **The highest price a call can have**, from its token prices and output limit. This is the strongest, but many setups do not give those numbers. It can be added later.

## Consequences

- **Costs that are not reported.** Such a call keeps what it reserved. An application with one work item still gets one such call. A price in the providers file solves this.
- **No share is kept back.** Before, a call was refused once less than a share was left. Now an early agent can use money that a later agent or a judge needs. Its own `allow spend` limit prevents that.
- **A call can still cost more than was left.** It settles, and the limit is passed by the difference. No further call then fits.
- **A failed call that nobody retries keeps its reservation** for a later run, and can make another call short.
- **Waiting takes time.** Work items that could run at the same time run one after the other when money is short.
- **`Budget.ThresholdReached` keeps its rule:** spent plus reserved money, looked at when a work item ends. No call reserves more than before, so the event does not come earlier for the same spending.
- **Tokens are not affected.** A token reservation is an estimate of the call itself, not a share.
