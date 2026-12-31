# Translator: English to Bangla

A small AgentOS application. A reader copies the English sentence by sentence and notes idioms, names and register. A
translator writes the Bangla. A judge from another model family then compares the two, and a translation that scores below 0.8
is sent back with the judge's reason, at most twice. If it still does not pass, nothing is published and the run says why.
Both agents answer with JSON that fits their declared type. The translation is shown as plain text.

## Run it

1. Copy `run/providers.example.json` to `run/providers.local.json` and `run/quality.example.json` to
   `run/quality.local.json` (git ignores both copies). Fill in two models from different families, and your provider's prices.
   Add a measured `Accuracy` record for `judge` using [the calibration guide](../../docs/operations/calibration.md).
2. Have your provider key ready. The translator asks for it with hidden typing and forgets it when it ends. Never put it in a
   file. To be asked only once per terminal, set it there first:

   ```powershell
   $env:AOS_PROVIDER_KEY = Read-Host -MaskInput "Provider key"
   ```

3. Start the translator, then type or paste your text. Type `END` on a line of its own to translate it. It then asks for the
   next text; `QUIT` stops it.

   ```powershell
   ./samples/Translator/run/translate.ps1
   ```

   For a single run, give the text with `-Text "..."`, or a UTF-8 text file with `-File`. Use `-File` for long texts.

The translation is shown and saved in `run/output/`. If the terminal draws the letters badly, open the saved file instead.
Each text may use at most 2 USD and 10 model calls. A run makes three calls, two more for each revision, and one more for each
answer that does not fit its type.

## What to know

- **The live configuration ships without calibration.** Have a Bangla reader label translations for the gold set. The
  mandatory gate stays inconclusive until the judge qualifies. Remove any older provisional inline score.
- **The judge sees the reader's copy of the English,** not the original, because a gate's arguments are published artifacts. A
  sentence the reader drops would not be missed by the judge.
- **Choose a quick judge.** A model call that takes over five minutes fails the run, and a model that reasons at length can
  pass that on a few paragraphs.
- **To make it faster,** the translator's `reasoningEffort` is `low`. If translations get worse, or need more revisions, remove
  it. On OpenRouter, adding `:nitro` to a model id picks the fastest hosts, which can cost more. Each run prints how long
  every model call took.
- **Long texts are not split.** One answer must fit the whole translation within `maxOutputTokens`.
- The text is sent to the model provider.

`run/recorded-turns.json` replays a run without a model. `TranslatorTests` uses it.
