# 0065 — A step's answer is checked against its declared type before it is published

| Field | Value |
|---|---|
| Status | Accepted (2026-12-31), with the answers under "Questions decided". Two of the three build items are built: see "Built so far". Using a provider's own structured output (point 6) is still to build |
| Date | 2026-12-31 |
| Affects | AOL §4.6 (work arguments), §5.1 (schemas out), §5.3 (refinements), §5.6 (conformance checks); Runtime §8.4 (reasoning loop), §9.2 (inference gateway); Domain Model §7.4 (artifacts) |
| Builds on | [ADR-0012](0012-aol-nominal-type-system.md) (nominal types), [ADR-0014](0014-durable-steps-journal-and-reconciliation.md) (journal and resume), [ADR-0032](0032-remediation-feedback-as-untrusted-data.md) (feedback is data), [ADR-0035](0035-expression-language-cel.md) (expressions), [ADR-0044](0044-running-a-contracts-criteria.md) (gates and revisions), [ADR-0048](0048-transport-fallback-chain.md) (fallback) |
| DevWeave | AOS-ADR-0065-TYPED-RESULTS, for AOS-REQ-TYPED-RESULTS |

## Context

An author writes `capability ReadInvoice(text: Text) -> Invoice`. It looks like a promise that the step returns an invoice. It is not. Checked against master at `2fb3904`, by reading the code and compiling small programs:

| What happens today | Effect |
|---|---|
| Only the type's name reaches the runtime. It labels the published text | Any text is published as an `Invoice` |
| The model is never told the type | It answers in prose, unless the author describes the shape in the role |
| `Pay(read.output.total)` compiles, and the step is sent the whole answer | A later step cannot be given one field |
| `Pay(read.output.nothing)` compiles too | A misspelt field is not noticed |
| A type may name a field twice, and a rule may name a field that does not exist (`where size(nam) <= 3`) | Harmless while nothing is checked. Once answers are checked, no answer could pass |
| All four samples declare record types and answer in prose | A check that is simply switched on stops them |

The language already foresees this decision. AOL §5.1 (locked) says every data type has a JSON Schema projection that is used for a model's structured output. §5.3 says rules on fields are checked when an artifact is published. The compiled module already holds every field, type and rule, so nothing in a package has to change.

### What providers offer

Read on 2026-12-31.

| Provider | What it offers | What it does not promise |
|---|---|---|
| [Anthropic](https://platform.claude.com/docs/en/build-with-claude/structured-outputs) | `output_config.format` with a JSON schema, also together with tools | Text lengths are not enforced. Models up to 5.5 may change the capital letters of an enum value. Number limits, recursive types and maps are not supported. In rare cases an answer still does not match |
| [OpenAI](https://developers.openai.com/api/docs/guides/structured-outputs) | A strict JSON schema. The top level must be an object, and every field must be listed as required | A refusal or a cut-off answer does not follow the schema. The guide does not say how it combines with tools |
| [OpenRouter](https://openrouter.ai/docs/guides/features/structured-outputs) | `response_format` with a JSON schema | Support differs between the endpoints of one model, and strictness is enforced differently by each provider |

None of them can be the check. All of them can make the first answer more likely to fit.

## Decision

**The runtime asks for the declared shape, checks every final answer against the type itself, and publishes only an answer that fits. An answer that does not fit goes back to the model with what is wrong, at most twice. A provider's own structured output is only a help.**

### 1. Which answers are checked

| Option | For and against |
|---|---|
| **A. Every capability that returns something other than `Text`** | The declaration means what it says. Applications that declare a type and answer in prose must change |
| B. Only where the author adds a mark, such as `checked` | Nothing stops. But an unmarked type still looks like a promise and is not one, which is the fault this decision removes |
| C. Only where the operator switches it on | The same application is safe on one server and not on another, and later steps cannot rely on fields |

**Choice: A.** A capability that returns `Text`, or a plain other name for it, is published exactly as before.

It stops applications, so the change is made gentle in three ways:

- A step that began before the upgrade is finished under the old rule. The start of a step records that its answer will be checked. A step without that record is not checked.
- `aos check` tells an author which work items are now checked.
- The upgrade guide names the change and the two ways out: keep the type and let the model answer in that shape, or declare `-> Text`.

### 2. How a value is written

The answer is JSON. These are the forms the model is asked for, and the forms that are published.

| AOL type | JSON |
|---|---|
| `Text`, `Id` | Text. An `Id` is not empty |
| `Bool`, `Int`, `Decimal` | `true` or `false`; a whole number; a number. Read exactly, never through a binary fraction, so `0.10` stays `0.10` |
| `Money` | `{"amount": 12.50, "currency": "EUR"}` |
| `Score`, `Percentage`, `Tokens` | A number from 0 to 1; a number where 80 means 80 %; a whole number from 0 |
| `Duration`, `Bytes` | Text with a unit, as in AOL: `"30 min"`, `"5 MB"` |
| `Date`, `Timestamp`, `Url` | Text: `2026-12-31`; a date and time with its offset from UTC; an absolute web address |
| `List<T>`, `Set<T>` | A list. A set with a repeated value does not fit |
| `Map<K, V>` | An object. `K` must be a type that is written as text |
| `enum` | The member's name |
| `union` | An object whose `case` field names the case, with the case's own fields beside it. AOL tests already write it so |
| `T?` | Left out, or `null`. Both mean absent |
| `Ref<A>` | Not possible in an answer: a model cannot know a version and its hash |

Smaller rules:

- **A missing field** with a default gets the default. Without one, and without `?`, it is an error.
- **A field the type does not have** is left out of what is published, and the check records its name. The answer is not refused, because every declared field is there. The model's full answer stays in the journal.
- **A number written as text**, such as `"12,50"`, does not fit. Guessing what a comma means is how amounts go wrong.
- **An enum value** that differs only in capital letters is accepted and written as declared, when just one member matches.
- **A name that occurs twice** in one object does not fit, because two readers could see different values.
- The answer must be the JSON and nothing else. One pair of code-block marks around it is removed, because many models add them. JSON is not searched for inside prose.
- A result that is one bare text-like value, such as `-> Date`, is taken as it is written, without quotation marks.
- What is published is written in one fixed way: declared field order, absent fields left out, defaults filled in. The same answer always gives the same hash.

### 3. Rules on fields (`where`)

A rule such as `lines: List<Line> where size(lines) >= 1` is part of the type.

| Option | For and against |
|---|---|
| **A. Check these rules together with the type** | What AOL §5.3 says. The evaluator exists. It goes one step further than the approved criteria, which speak of required fields and kinds |
| B. Check only fields and kinds, and leave the rules for later | Smaller. But an `Invoice` with no lines is published although its type forbids it |

**Choice: A**, agreed by the owner (question 2). A rule that cannot be worked out for an answer counts as not met. A rule that compares fields with each other, such as lines and a total, belongs in a contract and stays with AOS-REQ-CHECKED-NUMBERS.

### 4. What the model is asked

The runtime adds the type to the agent's instruction: the JSON schema, with each `where` rule as a description, and the request to answer with that JSON alone. It is the same text for every provider, so a fallback to another model changes nothing. It counts in the reserved tokens.

The schema comes from the compiled module by one function in the language library. The same function can later serve MCP and API descriptions, as AOL §5.1 intends.

### 5. The check, and asking again

- The check runs on a final answer, after all tool calls and after a split step has joined its parts. The parts themselves are `Text` and are not checked.
- It runs **before** the quality gate. A gate then only judges answers that have the right shape, and no judge is paid to read a broken one.
- An answer that does not fit is recorded as a failed criterion named `declared-type`, by the quality engine, with up to ten problems. Each names the field, what was expected and what was found: `lines[2].amount: expected a number, found the text "12,50"`. The hyphen keeps the name apart from any criterion an author can write. No new command is needed, and explanations and `aos run` already show criteria.
- The model is then asked again in a new turn, with its answer and the problems. The problems are quoted as data (ADR-0032), because they repeat words of the model.
- When the limit is reached, the execution fails, and the reason names the work item and the first problems. Nothing is published.

**How many tries.**

| Option | For and against |
|---|---|
| **A. Two more tries for each step, separate from the contract's revisions** | Small and predictable. A step with `revise max 2` makes at most five final answers |
| B. Count them as the contract's revisions | A step without a contract would have no second try, and a shape mistake would use up a revision meant for quality |
| C. No limit but the budget | A model that never fits spends all of it |

**Choice: A.** The number travels with the step, so a setting can be added later without changing the loop. Every try is an ordinary model call: it reserves money and tokens first, is journaled, and is refused when the budget is used up.

**Resuming.** The check needs only the recorded answer and the compiled type, so it gives the same result each time. A recorded result is reused. If the run stopped between the answer and the result, the check runs again without a model call.

**Who enforces it.** The runtime's loop, like the quality gate. The kernel does not learn AOL types. Agents cannot publish by another way: the loop is the only place that sends the publish command.

### 6. The provider's structured output

| Option | For and against |
|---|---|
| A. Never use it | One path. More second tries, which cost money |
| B. Rely on it where it exists | No check for what providers do not promise, and different behaviour for each model |
| **C. Use it where the offering says it can, and always check** | Fewer second tries, and the same guarantee everywhere |

**Choice: C.**

- It is used when the offering lists the capability `structuredOutput`. The ModelLattice import already sets it. An author can write `prefer structuredOutput`.
- The gateway sends a simpler schema that both providers accept: every object closed, every field required, an optional field allowed to be `null`, unions as `anyOf`, no limits and no formats.
- It is not sent for a result that is not a record, or a type that contains itself or a `Map`. Such answers are only checked.
- It is not sent when the step offers tools, because OpenAI's guide does not say how the two combine. This can be widened later for each provider.
- If the provider refuses the request because of the schema (status 400), the gateway sends it once more without the schema. A request refused in that way was not answered, so no answer is lost or counted twice.

### 7. Reading one field

- A work argument may name a field: `Pay(read.output.total)`, also through nested records: `read.output.supplier.name`.
- The step is sent only that value: a `Text` as it is, anything else as JSON. Its recorded input is still the whole version with its hash, so tracing does not change.
- Two arguments that name different fields of one result are two inputs, each under its own parameter name.
- **`aos check` refuses** a field that does not exist, a field of a `Text` result, a field whose type is not the parameter's, and a field that may be absent when the parameter does not allow that. It also refuses other expressions over a field, such as `size(read.output.lines)`, which today silently send the whole answer.
- A criterion may name a field of the subject in the same way: `CitationCoverage(subject.sections, findings)`. The samples need it, and AOS-REQ-CHECKED-NUMBERS builds on it.
- `aos check` also refuses a type with a repeated field name, a `where` rule that names an unknown field or function, and a result type that contains `Ref`, or a `Map` whose keys are not text.

### 8. What people, judges and later steps see

A published typed result is JSON. That is right for programs and later steps, and poor for reading and for judges that were calibrated on prose.

| Reader | Gets |
|---|---|
| A later step that names the whole result | The JSON |
| REST, the SDK, the event stream | The JSON, and a new field `format` with the value `json`. A text result has no such field |
| Built-in checks, model judges, and a person using `aos run` | A readable text made from the JSON by fixed rules |

The readable text:

- a record with one field: that field's text;
- a record with more: each field under a heading line `# name`;
- a list: its items, with a blank line between them;
- text: as the model wrote it.

A one-line value is not put into the heading line, because the citation check skips headings and would then miss a sentence.

A client that shows an answer while it is being written sees JSON being written.

The mark `format` needs one new column that may be empty, so old rows stay valid. A field of a result that was published without the mark cannot be read. A step that needs one stops with a message that says so.

## Changes to the samples

| Sample | Change |
|---|---|
| MarketBrief | The citation check reads `subject.sections`, because a title carries no citation. Roles lose their layout instructions |
| SupplierRiskReview | Recorded answers become JSON. The required sections follow from the type, so that check goes away or names the new headings |
| ReleaseNotes, Translator | Recorded answers become JSON |

The samples ship without calibrated judges. An application that has its own is affected: a judge's calibration examples hold the subject as text, and the subject is now the readable text of point 8. The upgrade notes tell its owner to compare the two, and to calibrate again if they differ. That costs model calls.

## How each criterion is met

| Criterion | Points |
|---|---|
| AC-1 Published when it fits, and one field can be read | 1, 2, 7 |
| AC-2 Nothing published, and the message names the field | 2, 5 |
| AC-3 Asked again, within the budget and the limit | 5 |
| AC-4 `Text` as before | 1 |
| AC-5 Same result on resume, on both stores | 5 |
| AC-6 Guide, reference and upgrade notes | 1, and build item 2 |

## Threats

| Threat | Answer |
|---|---|
| A document tells the model to add a field, such as `approved: true` | A field the type does not have is not published (point 2) |
| A document's text reaches the model again inside a problem message | Quoted as data and cut to 40 characters for each value (point 5) |
| An answer built to overload the check | An answer has at most 65,536 characters today. Nesting is limited to 64 levels, and rules have a bounded cost |
| A value has the right kind and is wrong | **Not solved here.** The check proves shape, not truth. Contracts, judges and AOS-REQ-CHECKED-NUMBERS are for that. The guide must say so |

## Build items

| Order | Item | Risk |
|---|---|---|
| 1 | The schema, the check and the readable text, as functions of the language library with their tests. No run changes | Medium |
| 2 | The check in the loop, asking again, resuming, fields in arguments and criteria, the compiler's new errors, the `format` mark, the samples, the guide, the reference and the upgrade notes | High |
| 3 | The provider's structured output, for both gateways | Medium |

After item 2 every criterion is met. Item 3 only saves second tries.

## Built so far

### Build item 1: the check

In `AgentOS.Language.Results`: `ResultType` gives the schema, the check and the readable text of a declared type.

Details that the points above leave open, as built:

| Subject | As built |
|---|---|
| What a rule can name | Its own value, as `value` or by the field's name, and the members of the module's enums. No other field |
| Units in a rule | Units of time are compared with each other, and units of size too, so `wait <= 1 hour` accepts `30 min`. Different currencies are not compared: the rule is then not met. A rule about `Tokens` or `Percentage` needs the unit, as in `size <= 1000 tokens` |
| The cost of a rule | At most two million steps. A rule that needs more counts as not met |
| Numbers | Every number of up to 28 digits is held exactly, with at most 28 decimals. One that cannot be held exactly is refused, never rounded. `5.0` is a whole number and is written `5` |
| `Money` | The currency is three capital letters |
| `Url` | `http` and `https` only |
| `Map` | Written with its keys sorted, because their order means nothing |
| Text | The character with the code zero is refused, because PostgreSQL cannot store it |
| Messages | Positions count from 0. At most ten undeclared fields are named, each once and without its position: `lines[].note` |
| A default that does not fit its own type | No result type can be made, and the reason names the field |

### Build item 2: in runs

Every run now asks for the declared type, checks the answer and publishes only one that fits.

| Subject | As built |
|---|---|
| Errors of `aos check` | AOL3049 a field that is not there; AOL3050 a field of the wrong type, or one that may be absent; AOL3051 an argument that works something out; AOL3052 a type no answer can have; AOL3053 a rule nothing can meet |
| Which result types are refused | Those of capabilities that a work item calls. A tool may still return a `Ref`: its answer is not checked here |
| Packages built before | They still run. A deployment warns when an answer cannot be checked, or when an argument names no field that can be read. The agent is then given the whole result, as before |
| A field of a result from before the upgrade | It cannot be read, so the execution fails and asks for a new one. A step that had begun keeps the whole result it was given |
| A type that changed while an execution ran | An accepted answer is not published for the changed type, and a field is not read from a result of another version of it. The run says so |
| An absent optional field | Sent to a step as `null`, and to a judge as empty text |
| Two fields of one result | Two inputs. The step still pins the whole version, once |
| Readable text | `# name` above each field, and the text alone when a record has one field |
| MarketBrief | `Claim` has a field `id`, which must begin with `[`, because the citation check finds ids in square brackets |

The kernel knows nothing of AOL types. It stores the mark `json`, refuses any other, and records on the start of a step that its answer is checked. Without these values, stored commands and events are written as before, so an approval given before the upgrade still matches its command.

## Not included

- Types for an application's own input, and for a tool's answer.
- Items of a list by number, and calculations in arguments.
- Rules that compare fields with each other (AOS-REQ-CHECKED-NUMBERS).
- Reading a result into a C# type in the SDK. The JSON makes it possible later.

## Consequences

- A declared result type becomes something a later step, a program or a contract can rely on.
- Applications that declare a record and answer in prose stop until they change.
- Some steps need an extra model call. The budget covers it, and explanations show it.
- Every instruction for a typed step becomes longer by its schema.

## Questions decided

The owner accepted the recommendation on all four on 2026-12-31.

| # | Question | Answer |
|---|---|---|
| 1 | Is the check on for every declared type, although applications that answer in prose must then change? | Yes. Only v0.1.0 has been released, so few applications can be affected, and the change gets harder with every release |
| 2 | Are `where` rules on fields checked as well? | Yes. They are part of the type the author wrote |
| 3 | Are two more tries enough as the fixed limit? | Yes. A setting can follow if a real application needs it |
| 4 | Is an undeclared field left out and noted, rather than refused? | Yes. Refusing costs a model call and gains nothing for the declared fields |
