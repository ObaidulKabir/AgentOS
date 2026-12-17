# Market Brief smoke test against a real provider

This runs the Market Brief sample once against a real OpenAI-compatible provider, end to end: two agents in a directed space,
the research handed over as a pinned artifact version, the brief judged by its quality gate, and every step journaled. It is
the first run of AgentOS outside recorded answers, so its purpose is to find what breaks, not to measure quality.

## What it can cost

The application caps spend at 10 USD. Every model call reserves its share before it is sent and is charged its real cost
afterwards, computed from the token prices in your providers file. A call that would pass the cap is refused before it is
sent. A run makes at least three calls (research, the brief and its judge), and up to two revisions with their judging.
What that costs depends on your models' prices and the length of the brief; the cap bounds it.

## Before you start

- The .NET 10 SDK.
- An account with an OpenAI-compatible provider. The examples use OpenRouter, so one key reaches models from several families.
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
   - In `quality.json`, set each `modelFamily` to the family of that model, for example the vendor's model line. The two
     families must differ.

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

## Reading the result

The run prints each admitted event in order. A healthy run shows the research step, the brief step, then the gate:

- `Quality.VerdictRecorded` for `CitationCoverage`: every factual sentence of the brief cites a finding such as `[c1]`.
- `ModelCall.IntentRecorded` and `ModelCall.Completed` for the judge, then `Quality.VerdictRecorded` for `Consistency`.
- `Quality.VerdictRecorded` for `Readability`, which is advisory.
- `Quality.GateDecided`, then `Artifact.Published`, `Step.Completed` and `Execution.Completed`.

If the gate does not pass, the brief is revised up to twice, and each revision request quotes the failed criteria's
evidence. If it still does not pass, the execution fails and the reason names the criteria. Run again with the same
`-Execution` to resume a run that stopped part way, for example after a provider error.

## What this run does not show

- **The judge is not calibrated.** The quality file gives `Consistency` a provisional calibration record, marked as not
  measured, because gold-set calibration is not built yet. Its verdict exercises the gate; it is not evidence of quality.
- **No search tool is bound.** The Researcher works from the model's own knowledge. Add a tools file with `--tools` to give it
  one.
- **Token use and latency are not recorded per call.** Metering is not built; the budget uses each call's cost from the
  provider's reported tokens and your prices.
- **Escalation, waivers and human review are skipped.** The deployment reports them as warnings when the run starts.
