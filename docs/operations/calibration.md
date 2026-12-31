# Calibrate a model evaluator

Label a gold set against the same rubric and decision rule the application uses. Each row is a draft `subject`, the text of the criterion's other `inputs` (keyed by their argument names), and an independent `expectedPass` label. The labels are never sent to the judge.

```json
[
  {
    "subject": "The deadline is 31 March.",
    "inputs": { "findings": "Entries close on 31 March." },
    "expectedPass": true
  }
]
```

When the contract judges a typed result, write the subject as the gate sends it: text with a `# name` heading for each field, and only the field itself when the criterion names one, such as `subject.sections`. `aos run` prints a published result in the same form.

Use distinct cases. With the 95% Wilson lower bound and a minimum agreement of 0.8, a set needs at least 16 cases even if every answer agrees. Include both acceptable and unacceptable drafts representative of the intended workflow. An inconclusive response counts as a disagreement.

```sh
aos calibrate samples/MarketBrief/MarketBrief.aol --evaluator Consistency \
  --gold gold.json --judge judge --providers providers.json -o consistency.calibration.json
```

This makes one provider call per example after validating the set. It uses the named connection and the same prompt and decision rule the gate uses. An evaluator used only in an `outcome` contract is calibrated the same way. For an offline rehearsal, use `--recording answers.json` instead of `--providers`; the file is a JSON array with one `{ "score": 0.9, "confidence": 0.9 }` answer per gold case, in order. A replay checks the plumbing; it is not evidence that a live model will agree with the labels.

In the quality file, replace the previous inline number or provisional object with a path to the generated record. Relative paths resolve from the quality file's directory.

```json
{
  "calibration": {
    "Consistency": "consistency.calibration.json"
  }
}
```

Keep the existing `evaluators` and `offerings` sections. A mandatory criterion requires a record whose lower bound is at least 0.8; its judge must also meet model requirements and independence rules. The record includes the gold-set hash, offering, measurement date, agreement counts, and rubric and decision-rule identity. Recalibrate when changing the rubric, decision rule, or model behind an offering. Store the record with trusted deployment configuration; validation checks structure and consistency, not who produced it.

## Offline single-machine demo

The demo bundles a synthetic set and scripted judge answers, separate from the live Market Brief sample. To regenerate its record to a new file from the repository root:

```sh
aos calibrate samples/MarketBrief/MarketBrief.aol --evaluator Consistency \
  --gold infra/demo/calibration-gold.json --judge judge-1 \
  --recording infra/demo/calibration-answers.json -o infra/demo/new.calibration.json
```

Use the replay record only for that scripted demo.
