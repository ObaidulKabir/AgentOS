# 0050 — A timer is kernel state with a purpose; firing it is an admitted command, and a fired deadline fails its execution in one commit

| Field | Value |
|---|---|
| Status | Proposed (implemented for review) |
| Date | 2026-12-18 |
| Affects | Runtime §11 (RT-11), §14; Domain Model §13 (commands and events); AOL `budget { wallTime <= … }` |
| Builds on | [ADR-0003](0003-execution-consistency-and-single-owner.md) (atomic state and event commits), [ADR-0004](0004-admission-of-all-state-changes.md) (every state change is admitted), [ADR-0014](0014-durable-steps-journal-and-reconciliation.md) (timers are durable), [ADR-0017](0017-ports-and-postgresql-first-mvp.md) (ports), [ADR-0036](0036-durable-execution-built-on-kernel.md) (built on the kernel) |
| Work item | DevWeave `AOS-W-DURABLE-TIMERS` (requirement `AOS-REQ-DURABLE-TIMERS`) |

## Context

ADR-0014 requires timers that are stored with the execution, delivered as commands, and never held only in memory. Nothing implemented them, so a `wallTime` budget was reported as not enforced and an execution could stay `Running` forever. Retry back-off and approval timeouts need the same mechanism later.

## Decision

1. **A timer is part of the execution's state.** It has a name (used once per execution), a purpose, a due time and a status: `Set`, `Fired` or `Cancelled`. `SetTimer`, `CancelTimer` and `FireTimer` are admitted commands that emit `Timer.Set`, `Timer.Cancelled` and `Timer.Fired`.
2. **The purpose decides what firing does, and the kernel owns that transition.** `deadline` fails the execution. `wake` only records `Timer.Fired`, for whoever waits on it. A new use adds a purpose, or reacts to a `wake`; setting, storing and finding timers stay as they are.
3. **A fired deadline commits `Timer.Fired` and `Execution.Failed` together.** No crash can leave a deadline fired on an execution that still runs.
4. **The kernel checks the time again.** A timer fires only when the admission clock has reached its due time. A command that comes early changes nothing and does not use up its idempotency key, so the same command fires the timer later.
5. **Firing is at least once, with one effect.** Every host uses the key `fire-timer:<execution>:<name>`. A repeat is a duplicate, and any other attempt finds the timer no longer set.
6. **A timer of an ended execution never fires.** Firing requires a running execution, so ending one does not have to cancel its timers.
7. **Finding due timers is its own port,** `ITimerStore`. `TimerService` asks it for due timers and sends the commands. The API host polls once a second, starting with whatever came due while it was down. PostgreSQL keeps timers in `kernel.timer`, with an index on those still set.
8. **`wallTime` counts from the execution's start event.** The runner sets one `deadline` timer after the start, so a resumed run gets no more time. The limit is a duration, or an input with a default one; the smallest limit wins, and one that cannot be read is reported.
9. **A run watches its own deadline.** When it fires, the run stops its open calls and returns the reason. The wait is only an alarm; the stored timer is what counts.
10. **Setting and cancelling need `timer.set`; firing needs `timer.fire`.** Only the host holds them.

## Alternatives considered

- **A cancellation timeout in the runner.** Rejected: it is lost when the host stops, which ADR-0014 forbids.
- **`Timer.Fired`, then a separate `FailExecution`.** Rejected: a crash between the two leaves the execution running with its deadline spent.
- **Adding the due-timer query to `IExecutionStore`.** Rejected: only the timer service needs it, and every store and test double would have to carry it.

## Consequences

- Executions of an application with a `wallTime` limit have one more event, `Timer.Set`, after `Execution.Started`.
- A model call that is open when the deadline fires is cancelled on this side. The provider may still charge for it.
- `aos run` has no timer service. A deadline that passes between runs fires when the execution is next resumed, or when an API host for the same application runs on the same store.
- A host that stops between the start and `SetTimer` leaves no timer until the execution is resumed. The deadline is then counted from the original start.
- An execution started before this change fails if it is resumed after its limit has passed.

## Open questions for review

1. Should an API caller be able to choose the deadline? An execution has one text input today, so a `Duration` input always has its declared default.
2. Should `warn at` also apply to wall time? It covers money and model calls only.
3. Should starting an execution and setting its deadline be one commit, which would close the gap in the fourth consequence?
