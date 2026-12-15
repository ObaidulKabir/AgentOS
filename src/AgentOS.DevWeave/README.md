# AgentOS.DevWeave

Lets an AgentOS runtime take ready work from DevWeave (the control plane) and run it through `LocalWorkRunner`.

- `AgentOsWorkExecutor` runs one claimed DevWeave work item as an AgentOS step. The execution id comes from the work
  item, so a retry or a take-over resumes the same execution and reuses the journaled model call.
  - completed -> reported `Completed` (a person still verifies and approves in DevWeave)
  - refused by governance -> reported `Failed` with the rule that refused it
  - anything else (for example a model call that did not return) -> given back so another agent can try
- `DevWeaveWorkerHost` keeps asking DevWeave for the next ready item until stopped. Run one per agent credential.

## Run it

```csharp
var http = DevWeaveMcpClient.CreateHttpClient(new Uri("https://devweave.example/"), agentToken);
var client = new DevWeaveMcpClient(http, tenantId, projectId);
var executor = new AgentOsWorkExecutor(localWorkRunner, tenant, issuer,
    new DevWeaveWorkMapping("MyApplication", "MyAssignee", "text", "pinned-offering-id"));
var loop = new WorkerLoop(client, executor, new WorkerOptions { EstimateMinMinutes = 5, EstimateMaxMinutes = 60 });
await new DevWeaveWorkerHost(loop, TimeSpan.FromSeconds(30)).RunAsync(ct: stopToken);
```

Requirements on the DevWeave side: an agent credential with the `ExecuteWorkflow` grant (it can claim, heartbeat and
report the work it holds) or `WriteKnowledge`, and work that a person has accepted. The mapping is one fixed
application, assignee and offering for every work item; the assignee must be a principal AgentOS admission knows.

## Building

`DevWeave.AgentClient` lives in the DevWeave repository. By default it is expected next to this one
(`..\DevWeave`); set `-p:DevWeaveAgentClient=<path to DevWeave.AgentClient.csproj>` to build from elsewhere.
CI checks DevWeave out beside this repository at the commit pinned as `DEVWEAVE_REF` in `.github/workflows/ci.yml`;
to take a newer client, move that pin and let CI prove it.
