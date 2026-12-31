# Market Brief Demo — Recorded Transcript

Captured from the scripted single-machine HTTPS demo (`infra/compose.yaml` + `infra/compose.demo.yaml` + `infra/demo/demo.sh`) using the development identity provider and recorded model answers. No live API keys, bearer tokens, or personal details are present.

It was captured before answers were checked against their declared type (ADR-0065). The same demo now lists two more `Quality.VerdictRecorded` events, one for each of the two answers.

Playable terminal recording: [market-brief-demo-recording.cast](market-brief-demo-recording.cast) (asciinema v2 format — play with `asciinema play docs/sales-kit/market-brief-demo-recording.cast`).

```text
$ docker compose -f infra/compose.yaml -f infra/compose.demo.yaml up -d api
Started postgres, migrate, certs, idp, and api (HTTPS on :8443).

$ docker compose -f infra/compose.yaml -f infra/compose.demo.yaml run --rm demo
demo: the server is ready on HTTPS
demo: got a token from the development identity provider
demo: a token sent over plain HTTP from another container is refused (400)
demo: a request without a token is refused (401)
demo: started Market Brief as execution brief-1797882286
demo: events: Execution.Started Timer.Set Space.Defined Step.Started ModelCall.IntentRecorded ModelCall.Completed Artifact.Published Step.Completed Step.Started ModelCall.IntentRecorded ModelCall.Completed Quality.VerdictRecorded ModelCall.IntentRecorded ModelCall.Completed Quality.VerdictRecorded Quality.VerdictRecorded Quality.GateDecided Artifact.Published Step.Completed Budget.ThresholdReached Agent.ProfileSwitched Execution.Completed 
demo: Market Brief completed
```