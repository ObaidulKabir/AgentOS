# 0037 — AOL autonomy and policy verbs map one-to-one onto kernel admission actions

| Field | Value |
|---|---|
| Status | Proposed |
| Date | 2026-12-01 |
| Affects | Runtime RT-04 (§4), new RT-14; AOL §4.2, §4.3 (autonomy boundary) |

## Context

The Autonomy and Policy stages of the admission pipeline (§4.1, stages 6–7) decide against a single
string key derived from the command type (`AutonomyKey`), currently one of `start`, `cancel`, `publish`,
`call`, `step`, `complete`, `fail` — the kernel's own execution-lifecycle actions. AOL's `autonomy { … }`
and `policy { … }` blocks are authored against a different, business-level vocabulary: `spend`, `delegate`,
`message`, `split`, `tools`, and apparently `call` taking a capability name (design review 2026-11-30,
build plan §12 fix #1: `allow call WebSearch`).

Two problems follow from there being no declared mapping between the two vocabularies:

1. **Collision.** The kernel's `call` key means exactly one thing: `BeginModelCall`/`CompleteModelCall`.
   AOL's `call <Capability>` means something else: permission to invoke a named capability. Today both
   compile to the same autonomy key, so an agent denied a specific capability by name could be read as
   denied (or allowed) model calls generally, and vice versa — a real widening/narrowing bug waiting to
   happen, not just a naming nit.
2. **No mapping at all.** `spend`, `delegate`, `message` and `split` have no kernel action to check against
   today, because the commands that would need them (capability invocation outside a model call, Coordination
   Broker interactions, delegation handshakes, work-item splitting) are not yet admitted commands. Per
   ADR-0004/RT-04, *nothing* changes state outside admission, so an autonomy rule with no corresponding
   admission action is not enforced — it is inert. `spend` is further confused by also being a budget
   dimension (ADR-0007 reserve/commit), which is a different pipeline stage from autonomy entirely.

Flagged in the 2026-11-30 design review (build plan §12, "Open gaps") as needing an ADR, and separately
raised as a Knowledge item in the DevWeave plan outline (`AOS-ADR-ACTION-VOCAB`).

## Decision

1. **One key per verb, one verb per key.** Every AOL-declared autonomy/policy verb maps to exactly one
   kernel `AutonomyKey`, and no kernel command may be checked under a key that collides with a different
   AOL verb. The kernel's own lifecycle actions are renamed to a namespaced form that cannot collide with a
   future AOL verb of the same short name: `execution.start`, `execution.cancel`, `artifact.publish`,
   `model.call`, `step.record`, `execution.complete`, `execution.fail` (matching the existing `AdmissionActions`
   grant names, §4.1 stage 4, so a command's permission key and its autonomy key are the same string).
2. **`spend` is not an autonomy key.** It is enforced exclusively by the Budget stage (stage 8, ADR-0007) and
   never registered in the autonomy/policy catalog under that name. The AOL compiler still reports it in
   effective-autonomy views (AOL §4.2), but it resolves to a budget check, not a `CommandRejected(autonomy)`.
3. **`tools` and `call <Capability>` require a capability-invocation command.** Until the AEE gains an
   admitted `InvokeCapability` command (RT-06/RT-07, ADR-0015) for tool calls made outside a model's own
   tool-use loop, `tools`/`call <Capability>` rules are accepted by the compiler but **not enforced** at
   runtime, and deployment must say so (a warning, not a silent gap) until this ADR's item 5 lands.
4. **`delegate`, `message`, `split` and `allocate` require their own commands.** They map to
   `coordination.delegate`, `coordination.message`, `work.split` and `resource.allocate` respectively,
   introduced when the Coordination Broker, the planner and the Resource Manager gain admitted commands for
   delegation handshakes, interaction posts, agent-proposed splits and allocations (§6, §7; Resource & Quality
   RQ-01, whose feasibility filter applies allocation policy such as AOL §3's
   `deny allocate where provider.region != config.region`). Until then they are accepted by the compiler and
   unenforced, under the same explicit-gap rule as item 3.
5. **No new autonomy key ships without this table updated.** Any future admitted command that an AOL verb
   should govern is added to RT-14's mapping table in the same change that introduces the command — the
   mapping is maintained once, centrally, not reinvented per feature.

| AOL verb | Kernel action key | Enforced today? |
|---|---|---|
| `start` | `execution.start` | Yes |
| `cancel` | `execution.cancel` | Yes |
| `publish` | `artifact.publish` | Yes |
| `call` (bare) | `model.call` | Yes |
| `call <Capability>` / `tools` | `capability.invoke` (new) | No — pending `InvokeCapability` command |
| `step` | `step.record` | Yes |
| `complete` | `execution.complete` | Yes |
| `fail` | `execution.fail` | Yes |
| `delegate` | `coordination.delegate` (new) | No — pending Coordination Broker commands |
| `message` | `coordination.message` (new) | No — pending Coordination Broker commands |
| `split` | `work.split` (new) | No — pending planner command |
| `run <Command>` | `command.run:<Command>` (ADR-0058) | Yes; a bare `run` covers every declared command, and the most restrictive rule wins |
| `read <Workspace>`, `write <Workspace>` | `read.internal:<Workspace>`, `write.internal:<Workspace>` (ADR-0058) | No — pending the workspace file tools |
| `allocate` | `resource.allocate` (new) | No — pending allocation through the Resource Manager |
| `spend` | *(not an autonomy key — Budget stage, ADR-0007)* | Only the model-call count is budgeted today; money is not |

The table is implemented as `AutonomyActions` in `AgentOS.Runtime.Services`, the seam where a compiled
application becomes an admission catalog.

## Alternatives considered

- **Keep the kernel's lifecycle keys as the only vocabulary, and have the compiler reject `tools`/`delegate`/
  `message`/`split`/`spend` as unsupported.** Rejected: the charter and AOL already treat these as first-class
  autonomy verbs (02-aol-language.md §4.2 examples); refusing to compile them would block every sample that
  uses collaboration or tool-effect autonomy, well before those runtime commands are needed for anything else.
- **A separate autonomy-only vocabulary, disjoint from admission's action keys.** Rejected: it would let an
  autonomy rule reference an action that has no corresponding admitted command (or vice versa) with nothing
  to catch the mismatch; using the same string for both means a missing mapping is a lookup miss, not a
  silent divergence between two tables that must be kept in sync by hand.
- **Fix only the `call` collision now and leave the rest as prose.** Rejected: the collision and the missing
  mappings are the same defect (no declared one-to-one correspondence); fixing one without naming the table
  for the rest would leave the next command addition to guess a key by convention again.

## Consequences

- `AdmissionPipeline.AutonomyKey` and `ActionFor` collapse into one mapping (they already return nearly the
  same strings per command type); `AutonomyFor`/`PolicyFor` and `HasGrant` look up the same key.
- Deployment reports a warning (not a silent drop) for every declared rule admission cannot enforce yet —
  `tools`, `call <Capability>`, `delegate`, `message`, `split`, `allocate`, a `spend` limit, or a verb AOL does
  not define — so authors are not misled into thinking autonomy they wrote is already being checked. The
  warning comes from deployment (`aos run --local`, API startup) rather than the language checker, because
  whether an action is enforced is a property of the runtime, not of the language.
- The collision also existed one layer up: the language merged an agent's rules by first word
  (`AutonomyMerge.ActionKey`, ADR-0005 most-restrictive-wins), so `allow call` + `deny call WebSearch` became
  a single `deny call WebSearch` before deployment ever saw it. A bare `call` and `call <Capability>` now merge
  separately. Other verbs keep merging by first word, deliberately: that is what lets a `deny message` stop a
  later `allow message Researcher` from widening it.
- `InvokeCapability`, `DelegateWork`, `PostInteraction` and `SplitWork` (or equivalent) become required
  admitted commands before Collaboration (§6), tool-use-outside-model-loop, and agent-proposed splits (§7,
  RQ-planner) can be considered autonomy-governed; each is tracked as its own follow-up, not bundled here.
- Closes the `call` collision immediately (item 1) without waiting on any of the new commands.
