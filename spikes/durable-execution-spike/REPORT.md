# Durable-execution fault-injection spike — results

Run at: 2026-11-28T14:31:30.4068369Z
Baseline: final_state='result-of-call-1 | result-of-call-2 | result-of-call-3', external calls=3

| Scenario | Pass | Detail |
|---|---|---|
| step=1 boundary=after_intent | ✅ | 3 distinct result segments, exactly 3 external calls, idempotent on redundant re-run |
| step=2 boundary=after_intent | ✅ | 3 distinct result segments, exactly 3 external calls, idempotent on redundant re-run |
| step=3 boundary=after_intent | ✅ | 3 distinct result segments, exactly 3 external calls, idempotent on redundant re-run |
| step=1 boundary=after_external_call | ✅ | 3 distinct result segments, exactly 3 external calls, idempotent on redundant re-run |
| step=2 boundary=after_external_call | ✅ | 3 distinct result segments, exactly 3 external calls, idempotent on redundant re-run |
| step=3 boundary=after_external_call | ✅ | 3 distinct result segments, exactly 3 external calls, idempotent on redundant re-run |
| step=1 boundary=after_outcome | ✅ | 3 distinct result segments, exactly 3 external calls, idempotent on redundant re-run |
| step=2 boundary=after_outcome | ✅ | 3 distinct result segments, exactly 3 external calls, idempotent on redundant re-run |
| step=3 boundary=after_outcome | ✅ | 3 distinct result segments, exactly 3 external calls, idempotent on redundant re-run |
| step=0 boundary=after_all_steps | ✅ | 3 distinct result segments, exactly 3 external calls, idempotent on redundant re-run |

**10/10 scenarios passed.**
