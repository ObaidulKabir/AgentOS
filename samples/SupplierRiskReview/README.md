# Supplier Risk Review

The second AgentOS application. It exists to show that AgentOS is general: it differs from Market Brief in structure and runs
with no change to `src/`.

Two agents read the public [GLEIF](https://www.gleif.org) company registry at the same time, one for the supplier's identity
and one for its ultimate parent. A third rates the risk from both. Every answer is checked against its declared type before it
is used: a review without a recommendation, or with a rating other than Low, Medium or High, goes back to the model, at most
twice. The gate then asks an independent model whether the rating follows from the findings. One revision is allowed.

| | Market Brief | Supplier Risk Review |
|---|---|---|
| Agents | Two, in a directed space | Three, no space |
| Work | One after the other | Two readers at once, then one reviewer |
| Gate | Citations, then a judge | A judge; the type already requires every part |
| Budget | Money, with a profile switch at 80% | Money and number of model calls |
| Tool | `Search`, bound by whoever runs it | Two HTTP tools, ready in `run/tools.json` |

## Run it

1. Copy `run/providers.example.json` to `run/providers.local.json` and `run/quality.example.json` to `run/quality.local.json`
   (git ignores both copies). Fill in two models from different families, and your provider's prices. The analyst model must
   support tools. Add a measured `Grounding` record for `judge` using [the calibration guide](../../docs/operations/calibration.md).
2. Set the provider key in your own terminal. Never put it in a file.

   ```powershell
   $env:AOS_PROVIDER_KEY = Read-Host -MaskInput "Provider key"
   ```

3. Build the package and run it with a supplier's 20-character legal entity identifier (LEI). The registry needs no key.

   ```powershell
   dotnet run --project src/AgentOS.Cli -- build samples/SupplierRiskReview/SupplierRiskReview.aol -o supplier.aopkg
   ```

   ```powershell
   dotnet run --project src/AgentOS.Cli -- run --local supplier.aopkg --offering analyst --input 5493001KJTIIGC8Y1R12 --tools samples/SupplierRiskReview/run/tools.json --providers samples/SupplierRiskReview/run/providers.local.json --quality samples/SupplierRiskReview/run/quality.local.json
   ```

The application allows at most 4 USD and 12 model calls. A run makes six, or eight with a revision. Each answer that does not
fit its type adds one.

## Recorded answers

`run/recorded-turns.json` holds answers for an invented supplier. `SupplierRiskReviewTests` replays them through a provider on
the same machine. `aos run --turns` cannot replay them yet: a recorded turn carries no cost, so each call is charged its whole
reservation, and a run with tool calls passes the money budget before it finishes.

The live configuration ships without calibration. The mandatory `Grounding` criterion stays inconclusive until the judge
has a qualifying record. Remove the provisional inline score from any older local configuration.
