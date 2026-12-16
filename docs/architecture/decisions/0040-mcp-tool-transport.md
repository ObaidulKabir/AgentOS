# 0040 — MCP tools are called through the Tool Gateway over Streamable HTTP, with the same address rules as HTTP tools

| Field | Value |
|---|---|
| Status | Accepted (2026-12-17). Built: MCP tools over Streamable HTTP in the gateway, routed beside HTTP tools |
| Date | 2026-12-17 |
| Affects | Runtime §9.3 (Tool Gateway), RT-07; [ADR-0039](0039-tool-gateway-and-capability-invocation.md) step two (MCP tools) |
| Builds on | [ADR-0015](0015-capability-mediated-aee-and-gateways.md) (gateways hold credentials), [ADR-0039](0039-tool-gateway-and-capability-invocation.md) (admitted calls, journal, effect classes) |

## Context

ADR-0039 delivered HTTP tools and left MCP tools for a second step. Charter §13 and Runtime §9.3 name MCP servers as a tool source, and the MVP plan (W4) includes an MCP tool with the HTTP tool. Market Brief's search is an HTTP tool today, so MCP does not block it. It does block any application that reaches a tool through an MCP server.

The official .NET package `ModelContextProtocol` (version 2.4.1 on NuGet) provides a client. Two transports are common: **stdio**, which starts a local process and talks over its standard input and output, and **Streamable HTTP**, which talks to a remote server over HTTPS.

Stdio is a different security problem from HTTP. It has the runtime start a program named in configuration, with the process's own file, network and environment access. ADR-0015 requires that model and tool traffic go through gateways that hold credentials and enforce egress. A local process started by a gateway would sit outside that egress check unless it is confined, and confinement is a separate decision.

## Decision

1. **Transport: Streamable HTTP only, for now.** An MCP tool is reached over https, or http on this machine, as an HTTP tool is (ADR-0039 rule 5). The address is the only host the gateway calls. Stdio servers are refused at load time with a message that names this ADR.
2. **MCP is a tool gateway implementation, not a new path.** An `McpToolGateway` implements the same `IToolGateway` used by the HTTP tool gateway. The loop, admission, journaling, effect classes, and the five-round limit are unchanged (ADR-0039 amendment).
3. **Tools are declared, not discovered.** The tools file names each MCP tool it may call: the server address, the tool name on that server, the effect class, and the key variable. The runtime does not accept every tool a server lists. A tool the server lists but the file does not name is never offered to a model.
4. **Effect classes come from the file.** MCP has no effect declaration, so the operator sets the class for each tool. A tool declared as `read.*` that performs writes is the operator's responsibility; the file is reviewed like any other environment configuration.
5. **Keys stay out of files.** The key is read from the named environment variable (ADR-0039 rule 4). It is sent in the Authorization header to the MCP server only, as the HTTP tool does.
6. **Idempotency.** An MCP call that is a write carries the call's idempotency key where the server's tool schema declares one. Otherwise a write whose answer is lost is held for review, as for HTTP tools (ADR-0014 rule 5).
7. **Stdio is a separate decision.** It returns only with its own ADR covering process confinement, which may use a container or an OS sandbox. Until then no application can name a stdio server.

## Alternatives considered

- **Stdio now, with the process trusted like an HTTP tool.** The fastest route to local tools, but the process has access the gateway cannot check. Rejected for this step.
- **Discover and offer every tool a server lists.** Less configuration, but it lets a server add tools without review. Rejected: the operator names each tool.
- **Call MCP servers from the model's own tool-use loop, outside the gateway.** Rejected by ADR-0039 point 7 as amended: every tool request is admitted and journaled.

## Consequences

- One new dependency: the `ModelContextProtocol` package. It is used only by the gateway project, behind `IToolGateway`, so the loop does not change if the package is replaced.
- The tools file gains MCP entries: server address, server tool name and key variable.
- Stdio-based MCP servers, including common local ones, cannot be used until the follow-up decision.
- Tests use a local Streamable HTTP server in the test project, so CI stays offline, as the HTTP tests do.

## Decisions taken on acceptance

1. **One session per run.** The gateway opens one MCP session per server on first use and keeps it until the gateway is disposed. The session id is not yet written to the journal, so a resumed run opens a new session. That is a known gap, and it does not repeat a write, because writes are held for review after an unknown outcome (ADR-0039).
2. **Arguments are not checked against the server's schema yet.** The schema check was proposed, but it needs the schema fetched and cached, so it waits for the next step. Arguments reach the server as the model wrote them.
3. **Stdio is a separate decision,** as proposed.

## Built

- `McpToolGateway` in `src/AgentOS.Gateways/Tools/McpToolGateway.cs`, using the `ModelContextProtocol` package 2.4.1 (the official SDK).
- `RoutedToolGateway`: each capability goes to the gateway for its kind, so HTTP and MCP tools can be used in one run.
- The tools file takes an `mcp` entry with `endpoint` and `tool`. Stdio is not accepted, and an insecure address is refused when the file loads.
- Tests: 8 gateway tests against a fake Streamable HTTP server, and 2 tools-file tests.

## Open questions for review

1. **Session handling.** Does the gateway open one MCP session per run, or per call? Proposed: one session per run, closed when the run ends, with the session id recorded in the journal so a resumed run can reopen it.
2. **Tool schemas.** Should the gateway check a model's arguments against the server's declared input schema before sending? Proposed: yes, and a mismatch is answered to the model as an error without being sent.
3. **Stdio follow-up.** Which confinement approach is preferred for the follow-up ADR: a container per server, or an OS-level sandbox? Not needed for this decision.
