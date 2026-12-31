# AgentOS.Client

Starts executions over the AgentOS REST API and awaits them, with bearer tokens (ADR-0046).

```csharp
using var issuer = new HttpClient();
using var tokens = new ClientCredentialsTokenProvider(issuer, new ClientCredentials
{
    Issuer = new Uri("https://login.example/realms/acme"),
    ClientId = "order-service",
    ClientSecret = secret, // from your secret store
});
using var http = new HttpClient { BaseAddress = new Uri("https://agentos.example/") };
var client = new AgentOsClient(http, tokens);

var started = await client.StartAsync(new StartRequest("MarketBrief", input, executionId: "brief-2026-12"));
var outcome = await client.AwaitAsync(started.Execution.Id);
if (!outcome.Succeeded)
    Console.Error.WriteLine($"{outcome.Execution.Phase}: {outcome.EndEvent?.Payload}");
```

- **Repeating a start is safe.** Send the same `StartRequest`, or one with the same execution id and idempotency key, and you get the same execution with `Duplicate` set. A key belongs to the execution it first started: a repeat that names another id returns the original execution and starts nothing. A key still needs an execution id.
- **Awaiting outlives dropped connections.** `AwaitAsync` and `FollowAsync` reconnect from the last event received. After `MaxReconnects` failures in a row they throw `AgentOsConnectionException`, whose `LastSequence` is where to continue.
- **A failed execution is an outcome, not an exception.** Exceptions mean the request was refused or the connection was lost.
- **Completed does not mean checked.** `Execution.Acceptance` says how the outcome of an ended execution stands: `Accepted`, `Rejected`, `Inconclusive` or `NotEvaluated`. `Execution.Outcome` names the artifact version that is the outcome. `GetOutcomeAsync` returns the report: each criterion's result with its evidence, and the versions that fed the outcome.
- **A typed result is JSON.** The payload of `Artifact.Published` then has `"format": "json"`, and its `content` fits the type the application declares. Without `format`, `content` is text. The check proves the shape of the content, not that it is true.
- **Refusals are typed.** `UnauthenticatedException` (401), `ForbiddenException` (403), `NotFoundException` (404) and `CommandRejectedException` (policy, budget, conflicts). `DecidingStage` names the admission stage, or one of `RefusalStages` when the host refused the request before admission.
- **Other token sources** implement `ITokenProvider`. Tokens are sent over HTTPS, or over plain HTTP to this machine only, and never appear in an exception or a log.
