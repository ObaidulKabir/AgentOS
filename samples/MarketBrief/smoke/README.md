# Market Brief smoke test against a real provider

This runs the Market Brief sample once against a real OpenAI-compatible provider, end to end: two agents in a directed space,
the research handed over as a pinned artifact version, the brief judged by its quality gate, and every step journaled. It is
the first run of AgentOS outside recorded answers, so its purpose is to find what breaks, not to measure quality.

## What it can cost

The application caps spend at 10 USD. Every model call reserves its share before it is sent and is charged its real cost
afterwards, computed from the token prices in your providers file. A call that would pass the cap is refused before it is
sent. A run makes at least three calls (research, the brief and its judge), one more for each round of searches, and up to two
revisions with their judging. An answer that does not fit its type adds a call, at most two for each step.
What that costs depends on your models' prices and the length of the brief; the cap bounds it.

## Before you start

- The .NET 10 SDK.
- An account with an OpenAI-compatible provider. The examples use OpenRouter, so one key reaches models from several families.
- A writing model that supports tool calls, because the Researcher searches the web.
- Two models from **different model families**: one writes the research and the brief, the other judges it. The gate needs
  the judge to be independent of the writer (L2), and it checks this by family.

## Steps

1. Copy the two example files in this folder and fill them in. Your copies are ignored by git.

   ```powershell
   Copy-Item samples/MarketBrief/smoke/providers.example.json samples/MarketBrief/smoke/providers.json
   ```

   ```powershell
   Copy-Item samples/MarketBrief/smoke/quality.example.json samples/MarketBrief/smoke/quality.json
   ```

   - In `providers.json`, set each `modelId` to your provider's id for the model, and set both prices for each model to your
     provider's prices in USD per million tokens. The example prices are deliberately high, so a forgotten price
     over-counts spend instead of under-counting it.
   - `maxOutputTokens` limits the length of one answer. The provider may refuse a call unless your credit covers an answer
     of that length, so a high limit needs more credit than the run will use.
   - In `quality.json`, set each `modelFamily` to the family of that model, for example the vendor's model line. The two
     families must differ. Add a measured `Consistency` record for `judge` using [the calibration guide](../../../docs/operations/calibration.md).

2. Put your key in the environment variable the providers file names, in your own terminal. Never put it in a file, and
   never paste it into a chat.

   ```powershell
   $env:AOS_PROVIDER_KEY = Read-Host -MaskInput "Provider key"
   ```

3. Optional: keep the run in PostgreSQL, so it survives the process and can be resumed. Use a database of its own: the
   tests recreate their database, `agentos_spike`, every time they run.

   ```powershell
   $env:AGENTOS_POSTGRES = "Host=127.0.0.1;Port=55432;Username=postgres;Password=<your password>;Database=<your smoke database>"
   ```

4. Run it.

   ```powershell
   ./samples/MarketBrief/smoke/run-smoke.ps1 -Topic "EU instant payments regulation"
   ```

## The search tool

`tools.json` gives the Researcher one tool, `Search`, on Exa's hosted MCP server. It needs no account or key, and its free use
is rate limited. The search queries are sent to Exa. For higher limits, create an Exa key, put it in an environment variable,
and name that variable in the tool's entry as `"apiKeyEnv"`. To use another provider, change the entry: the sample itself
names no provider.

A search that fails is returned to the model as an answer and does not stop the run. A step may use tools in five rounds; a
sixth fails it.

## Reading the result

The run prints each admitted event in order. A healthy run shows the research step, the brief step, then the gate:

- `Capability.InvocationRecorded` and `Capability.InvocationCompleted` for each search. If there are none, the Researcher did
  not search and its findings come from the model's memory.
- `Quality.VerdictRecorded` for `declared-type`, once for the research and once for the brief: the answer has the fields its type
  declares. An answer that does not is asked for again, at most twice for each step.
- `Quality.VerdictRecorded` for `CitationCoverage`: every factual sentence of the brief's sections cites a finding such as `[c1]`.
- `ModelCall.IntentRecorded` and `ModelCall.Completed` for the judge, then `Quality.VerdictRecorded` for `Consistency`.
- `Quality.VerdictRecorded` for `Readability`, which is advisory.
- `Quality.GateDecided`, then `Artifact.Published`, `Step.Completed` and `Execution.Completed`.

If the gate does not pass, the brief is revised up to twice, and each revision request quotes the failed criteria's
evidence. If it still does not pass, the execution fails and the reason names the criteria. Run again with the same
`-Execution` to resume a run that stopped part way, for example after a provider error.

A run that fails prints what it got done before the reason: its events, the work that finished, the last draft of work that
did not, its quality checks, and the cost of the calls that were answered.

## What this run does not show

- **No labelled gold set is bundled.** The live judge cannot decide `Consistency` until its calibration record qualifies.
  Remove any provisional inline score from an older local copy of `quality.json`.
- **Sources are not checked.** The Researcher is told to cite only pages its searches returned, but nothing verifies that a
  cited page was found or that it supports the claim. The gate compares the brief with the findings, not with the sources.
- **Token use and latency are not recorded per call.** Metering is not built; the budget uses each call's cost from the
  provider's reported tokens and your prices.
- **Escalation, waivers and human review are skipped.** The deployment reports them as warnings when the run starts.
