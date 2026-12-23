# Security review of ADR-0058: isolated commands and workspace files

| Field | Value |
|---|---|
| Status | Accepted by the owner on 2026-12-24. Its recommendations are decisions 12 to 16 of ADR-0058 |
| Reviews | [ADR-0058](../decisions/0058-isolated-commands-and-workspace-files.md), its four open questions, and the threats it leaves open |
| Requirements | `AOS-REQ-ISOLATED-COMMANDS`, `AOS-REQ-WORKSPACE-FILES` (High risk) |

## What is being protected, and from whom

The attacker is **the model's output**. A file in the workspace, a web page or a tool answer can steer the model into running a declared command with harmful parameters, or into writing harmful code that a later build or test runs. Anything a command runs is therefore untrusted code. The review assumes that code will try to:

1. escape the container onto the host;
2. reach another tenant's or another execution's sandbox;
3. send data out, over the network or through DNS;
4. read secrets that were copied in, or that sit on the host;
5. use up the machine (CPU, memory, processes, disk);
6. leave something behind in the patch that a person then applies.

## Question 1: is a hardened container enough by default?

**Facts:**

- A normal container (runc) shares the host's kernel, so one kernel bug is enough to escape. Rootless mode limits what an escape reaches, but does not stop it.
- gVisor (`runsc`) puts a kernel written in user space between the code and the host kernel. It runs on Linux on x86_64 and ARM64, and installs as a Docker or containerd runtime.
- It costs time on build-like work. Google's own example is a build that takes 10 s natively and 13 s under gVisor. Their file system changes since 2023 have reduced that, and the overhead on calls into the kernel remains. These are the vendor's figures; we should measure our own.
- gVisor documents no setup for Docker Desktop on Windows. Docker's own stronger isolation there (Enhanced Container Isolation, based on Sysbox) needs a Docker Business subscription and has gaps on WSL 2.

**Recommendation:** decide by how the deployment is used.

| Deployment | Default runtime | If it is not available |
|---|---|---|
| A server, or any deployment with more than one tenant | gVisor (`runsc`), hardened as in ADR-0058 decision 6 | Refuse to run commands. Never fall back silently to a weaker runtime |
| One person on their own machine (`aos` in development mode) | A hardened normal container. Docker Desktop's VM is the boundary to Windows | Allowed, with a warning on start that says the isolation is weaker |
| A tenant whose policy asks for more | A micro-VM, or a remote sandbox (later backends) | Refuse |

A slice should measure a real `dotnet build` and `dotnet test` of a sample repository under gVisor against a normal container, and record the numbers in ADR-0058.

## Question 2: how may a command reach a package registry?

**Facts:**

- An allow-list on the proxy alone leaks through DNS: code can hide data in the names it looks up. A 2026 advisory showed exactly this bypass in an AI-agent sandbox product, whose allow-list covered HTTP and HTTPS but not DNS.
- Install scripts are the usual way malicious packages run code, and npm 12 now turns them off by default. Attackers have moved to code that runs when a package is imported, or when its command runs, so switching scripts off is not enough on its own.
- Other agent sandboxes deny everything by default and allow named hosts. Some go further and allow a registry only to the package manager's own program, or only for downloads (GET).

**Recommendation:**

1. **Grant network per command, not per workspace.** Split getting dependencies from using them:
   - a declared `restore` command may reach the registries it names;
   - `build` and `test` run with no network (`--no-restore`).

   Code that a package brings in then runs where it can no longer send anything out.
2. **Use a registry mirror by default on servers.** The deployment names a mirror, or a caching proxy, that it controls. Commands may reach only that, and the deployment can pin, scan or block versions there. A public registry needs an explicit grant on the command, and the compiler warns about it.
3. **No DNS inside the sandbox.** The container has no resolver. Its only route out is the egress proxy, which looks names up itself and lets through only `CONNECT` to allowed host names on port 443. Direct IP addresses, private address ranges and the cloud metadata address (169.254.169.254) are refused, and every connection is logged.
4. **Downloads only, where it can be seen.** A proxy that only tunnels HTTPS cannot see the HTTP method. Limiting a registry to downloads therefore needs the mirror, not the tunnel: one more reason for item 2.
5. **Install scripts off where the tool allows it** (`npm ci --ignore-scripts`, or npm 12's default). This is defence in depth only. The boundary is item 1.

## Question 3: how does AgentOS reach the container runtime?

**Facts:**

- Whoever can use a root Docker socket is root on that host.
- Rootless Podman has no daemon. Rootless Docker still runs a daemon, but as the user.
- Containers that one rootless user starts share that user's user namespace, so they can attack each other from inside it.

**Recommendation:**

1. **Never a root Docker socket that the AgentOS process can reach.** A deployment that offers one is refused at start.
2. **Servers:** a separate sandbox host or VM, used for nothing else. AgentOS reaches it over an authenticated connection. On that host, rootless Podman starts each execution's containers with their own user ID range (`--userns=auto`), so two executions never share a user namespace.
3. **One person's machine:** Docker Desktop, or Podman's machine, runs containers inside its own VM. That VM is the boundary to Windows or macOS, which is acceptable for one person's own code under the warning of question 1.
4. **The port stays the same:** `ICommandSandbox` hides which of these is used, so changing hosts later changes neither the kernel nor AOL.

## Question 4: how long is a workspace kept, and who may read it?

**Recommendation:**

1. **It is in the Execution retention class** (Context OS §8.1). It is kept while the execution runs, then for a review window: 7 days by default, which the deployment may set up to 30. Then it is deleted. The patch artifact and the recorded command results follow normal artifact and journal retention.
2. **Who may read it:** the same callers who may read the execution's artifacts. No agent ever reads another execution's workspace. Operators get no standing access; reading a workspace for support is a time-bounded, audited grant.
3. **Erasure:** a workspace can be changed, so it is truly deleted, not crypto-shredded. A patch artifact that holds personal data is erased like any other artifact (CX-13, still awaiting legal review).

## What else the review found

These are not among ADR-0058's four questions, but each needs a line in the ADR:

1. **Secrets can be copied in with the code.** A repository or folder often holds `.env` files, keys or local settings. Copying in should leave out what the repository's `.gitignore` ignores, plus a deny list on by default (`.env*`, `*.pem`, `*.pfx`, `*.key`, `id_*`, `.npmrc`, `nuget.config` with credentials). An application must name an exception for each file it truly needs.
2. **The patch can carry something out.** Before a patch is published, it is scanned for strings that look like secrets, and for changes to files that run during a build (build scripts, CI workflows, package scripts). Each finding is flagged to the person who reviews the patch. The patch is not refused, because the person decides.
3. **Checking paths on the host races with links.** Checking a path on the host and then opening it leaves a gap in which a command can swap in a link. File operations should run inside the sandbox, or through a helper that opens every path relative to the workspace and refuses to leave it (`openat2` with `RESOLVE_BENEATH` on Linux), never through plain host file calls.
4. **Disk limits depend on the storage driver.** A size limit on a container volume is not enforced everywhere: overlay storage needs XFS project quotas, or a volume of fixed size. The slice that builds the container backend must prove that the limit holds, and refuse to start if it cannot be enforced.
5. **Images come from an allowed registry, pinned by digest, and are pulled by the runtime, not from inside the sandbox.** A command never pulls an image itself.

## What the owner accepted (2026-12-24)

1. gVisor required on servers and when more than one tenant shares a deployment, and a hardened normal container allowed on one person's machine with a warning.
2. Network per command, with restore separated from build and test; a registry mirror by default on servers; no DNS inside the sandbox.
3. No root Docker socket ever; a separate sandbox host with rootless Podman and a user ID range per execution on servers; the container tool's own VM on one person's machine.
4. Workspaces in the Execution retention class: a 7-day review window (at most 30), the execution's readers only, and true deletion.
5. The five further findings added to ADR-0058.

## Sources

- gVisor installation: https://gvisor.dev/docs/user_guide/install
- gVisor performance: https://gvisor.dev/docs/architecture_guide/performance/ and https://opensource.googleblog.com/2023/04/gvisor-improves-performance-with-root-filesystem-overlay.html
- gVisor in Docker Desktop (third party, not verified): https://dev.to/rimelek/using-gvisors-container-runtime-in-docker-desktop-374m
- Docker Enhanced Container Isolation: https://docs.docker.com/enterprise/security/hardened-desktop/enhanced-container-isolation/ and its limitations page
- Rootless containers with Podman: https://blog.nviso.eu/2026/02/03/rootless-containers-with-podman and https://www.redhat.com/ja/blog/user-flag-rootless-containers
- DNS bypass in an AI-agent sandbox: https://dbugs.ptsecurity.com/vulnerability/PT-2026-50674
- Egress control in other sandboxes: https://docs.docker.com/ai/sandboxes/network-policies, https://developers.cloudflare.com/sandbox/sdk/guides/outbound-traffic/, https://vercel.com/blog/a-sandbox-without-a-network-boundary-is-only-half-a-sandbox, https://workos.com/blog/agent-sandbox-egress-defaults, https://perspectives.nvidia.com/nvidia-openshell/agent-sandbox-restrict-ai-agent-specific-package-registries/
- Package supply-chain attacks in 2026: https://microsoft.com/en-us/security/blog/2026/05/29/33-malicious-npm-packages-abuse-dependency-confusion-profile-developer-environments, https://bleepingcomputer.com/news/security/malicious-npm-packages-evade-install-script-defenses-at-runtime, https://cloud.google.com/blog/topics/threat-intelligence/mitigation-guidance-for-supply-chain-compromise
