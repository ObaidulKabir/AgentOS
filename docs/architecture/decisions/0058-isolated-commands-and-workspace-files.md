# 0058 — An agent runs declared commands and edits files in a per-execution workspace, inside a container behind one sandbox port

| Field | Value |
|---|---|
| Status | Proposed (2026-12-24). The owner chose the container backend behind one sandbox port, the network off by default, and copy in and diff out for the workspace, on 2026-12-24. The owner accepted the [security review](../reviews/0058-sandbox-security-review.md) on 2026-12-24 (decisions 12 to 16). High risk: the owner's risk approval is needed before each slice is built. Slices 1 (declarations and admission) and 2 (the sandbox port and the container backend) are built. Slice 2 is for one person's own machine: see [As built](#as-built) |
| Date | 2026-12-24 |
| Affects | Runtime §8.6 (isolation tiers, RT-10, amended here), §9.3 (Tool Gateway); AOL autonomy (a new `run` verb and workspace declarations); Domain Model §10 (gate evidence) |
| Builds on | [ADR-0013](0013-typed-instructions-and-untrusted-data.md) (tool results are untrusted data), [ADR-0014](0014-durable-steps-journal-and-reconciliation.md) (journal before acting), [ADR-0015](0015-capability-mediated-aee-and-gateways.md) (no credentials or direct network in agent code), [ADR-0037](0037-autonomy-action-vocabulary-mapping.md) (action keys), [ADR-0039](0039-tool-gateway-and-capability-invocation.md) (tool calls are admitted), [ADR-0044](0044-running-a-contracts-criteria.md) (gate criteria), [ADR-0050](0050-durable-timers.md) (time limits), [ADR-0056](0056-approvals-and-questions-to-people.md) (approval parking), [ADR-0057](0057-streamed-model-output.md) (live output) |
| Requirement | `AOS-REQ-ISOLATED-COMMANDS` and `AOS-REQ-WORKSPACE-FILES` (both approved in DevWeave, High risk), from the owner's gap analysis of 2026-12-22 for interactive applications such as a console coding assistant |

## Context

A coding assistant built on AgentOS must let its agent do two things that AgentOS cannot do today:

- **Run commands:** build the code, run its tests, run a linter, and read what came back.
- **Read and change files:** list, read and search the code, and edit it.

Both are as dangerous as anything an agent can do. The commands and the edits come from a model, whose output is untrusted (ADR-0013), and a model can be steered by text in the very files it reads. A command can delete files, read secrets, call out to the network, or use up the machine. Today:

- The runtime design proposes isolation levels (§8.6, RT-10): in-process (T0), a sandboxed process or container (T1), and a micro-VM (T2). It says the level is chosen by policy from declared effects. It lists "run this generated code" under T2. It was never security-reviewed, and nothing of it is built.
- Tools go through an admitted `InvokeCapability` and the Tool Gateway (ADR-0039), and no tool runs anything locally.
- Agent code never holds credentials or reaches the network directly (ADR-0015).

The owner chose, on 2026-12-24:

1. one sandbox port, with a container backend built first and other backends later;
2. the network off by default;
3. copy in and diff out: the agent works on a copy, and its changes leave as a patch, never as edits to the user's own files.

## Decision

1. **One port, several backends.** Commands and file operations go through a port, `ICommandSandbox`, owned by the runtime behind the Tool Gateway. Agent code never touches it directly. Its backends:
   - **Container (built first):** Docker or Podman, configured as in decision 6, with gVisor as its runtime on servers (decision 12).
   - **Micro-VM (later):** for example Kata or Firecracker behind the same port, for tenants whose policy asks for more than gVisor.
   - **Remote sandbox service (later):** one the customer runs, or a hosted one, behind the same port.
   - **A restricted host process (development only):** for a developer's own machine. A deployment that serves more than one tenant, or whose policy asks for a container or stronger, refuses it.

   Which backend runs a workspace is chosen by the deployment and the tenant's policy, and the most restrictive one wins (RT-10). Neither the kernel nor AOL changes when a backend is added.

2. **A workspace belongs to one execution, and starts as a copy.** The application declares where a workspace comes from:
   - a git repository at a pinned commit, fetched by the runtime, not by the sandbox; or
   - a folder that is copied in when the execution starts.

   The user's own folder is never mounted. The workspace is a volume of its own, labelled with its tenant and execution, never shared, and deleted after the execution ends and its review window passes (decision 15).

3. **Changes leave as a patch.** When a step finishes, the runtime takes the difference between the workspace and its source and publishes it as an artifact of the work item: a unified diff, with the files it touches and their hashes. Applying the patch to the user's repository is a separate act, taken by a person or by a later step that needs approval. A gateway action such as opening a pull request is out of scope here.

4. **Commands are declared, not invented.** The application declares each command it allows, by name:
   - its program and fixed arguments, as a list, not a shell string;
   - the parameters the model may fill, each with a type and a pattern (for example a test filter);
   - its time, memory and output limits, and the hosts it may reach, if any (decision 6).

   The model asks for a command by name and fills only the declared parameters. A free shell exists only if the application declares one, for example `bash -c` with one free parameter. It is governed like any other command, and the compiler warns about it.

   The AOL shape, to be settled with the compiler when it is built, is roughly:

   ```aol
   workspace Repo {
     source git "https://github.com/acme/shop" at commit "<sha>"
     image "mcr.microsoft.com/dotnet/sdk@sha256:<digest>"
     limits { memory 4 GB, disk 10 GB }
   }

   command Test in Repo {
     run "dotnet" "test" "--no-restore" "--filter" filter
     parameter filter: Text matching "^[A-Za-z0-9_.=&|]{0,200}$"
     timeout 10 minutes
   }

   agent Coder {
     autonomy {
       allow read Repo
       allow write Repo
       allow run Test
       require approval for write Repo by role reviewer
     }
   }
   ```

5. **Every command and every write is admitted and journaled.** There are new action keys (ADR-0037):
   - **Running a command:** `command.run`, with the command's name as its target. Admission refuses a command the application does not declare, an agent with no rule allowing it, or a parameter that does not match, at the autonomy stage. Nothing runs.
   - **Reading files:** `read.internal`, with the workspace as its target.
   - **Writing files:** `write.internal`, with the workspace and the path as its target.

   A `require approval` rule parks the command or the write until a person with the role decides (ADR-0056).

   The journal records a command's intent before it starts, and then its result: the exit code, the cut output, whether it was stopped, and how long it ran. A run that resumes takes a recorded result and does not run the command again. A command that started and has no result was cut off by a crash. It is recorded as interrupted, the model is told so, and it is never re-run silently, because a command may not be safe to run twice.

6. **The container is closed by default.** Each command runs in a fresh container from the workspace's image, on the workspace volume, and the container is removed when the command ends. Its settings:
   - **Network:** none. A command that declares hosts reaches them only through an egress proxy owned by the gateway, which allows only those hosts and logs each connection. There is still no direct network (RT-10), and no DNS (decision 13).
   - **File system:** a read-only root, the workspace at `/workspace` as the only writable place, and a small `/tmp` held in memory.
   - **Rights:** a user that is not root, every Linux capability dropped, `no-new-privileges`, the runtime's default seccomp profile, and no host devices or sockets.
   - **Limits:** CPU, memory, a cap on processes, disk quota, output size and wall time. A command that passes its time limit is killed, and its result records that it was stopped.
   - **Image:** pinned by its digest. The deployment lists the images it allows, and the runtime pulls them, never a command (decision 16).
   - **Runtime access:** the AgentOS host talks to a rootless Docker or Podman, or to a separate sandbox host, never to a root Docker socket (decision 14).

7. **No secrets enter a sandbox.** A container gets no credentials, tokens or keys, only the environment values the application declares, which must not be secret. A step that needs a credential, such as fetching a private package or pushing a branch, goes through a gateway that holds it (ADR-0015).

8. **Output is cut and untrusted.** A command's standard output and errors are kept up to a limit: the start and the end are kept, and a note says how much was cut. They are the tool's answer, wrapped as untrusted data (ADR-0013). They may also be shown live through the output relay of ADR-0057; that is not journaled, and only the recorded result counts.

9. **File operations stay inside the workspace.** Every path is taken relative to the workspace root and normalized. A path that leaves the workspace is refused, and nothing outside is read or written. That covers `..`, an absolute path, and a link that points outside, which is checked on the resolved real path at the moment of access, not only on the name.
   - **Reads** (list, read, search) return the content as untrusted data, with limits on size and number of results.
   - **Writes** must name the hash of the content the agent read. If the file changed since then, the write is refused and the file is unchanged.
   - **The journal** records each write with the file's hash before and after. A run that resumes and finds the file already at the after-hash records the write as done, and never writes it twice.

10. **Gates cite recorded results.** A gate criterion may name a command's result: for example, the tests pass. The quality engine reads the recorded exit code and output and cites them as its evidence. It does not run the command again.

11. **Cost and time count.** A command's wall time and CPU time are charged to the step's budget, against its time and money caps. A workspace's disk use is bounded by its declared limit.

### Decisions from the security review (accepted 2026-12-24)

The [security review](../reviews/0058-sandbox-security-review.md) answered the four questions this ADR left open, and found five more safeguards. The owner accepted all of them on 2026-12-24.

12. **The container runtime depends on how the deployment is used.** A normal container (runc) shares the host's kernel, so one kernel bug is enough to escape, and code a model wrote is exactly the untrusted code that risk is about.

    | Deployment | Runtime | If it is not available |
    |---|---|---|
    | A server, or any deployment with more than one tenant | gVisor (`runsc`), hardened as in decision 6 | Commands are refused. There is never a silent fallback to a weaker runtime |
    | One person on their own machine (`aos` in development mode) | A hardened normal container; the container tool's own VM is the boundary to Windows or macOS | Allowed, with a warning at start that the isolation is weaker |
    | A tenant whose policy asks for more | A micro-VM or a remote sandbox (later backends) | Refused |

    gVisor slows build-like work (its makers' own example is 30%), so the container slice measures a real `dotnet build` and `dotnet test` under gVisor against a normal container, and records the numbers here.

13. **Network is granted per command, through a proxy, and never through DNS.**
    - A command, not a workspace, names the hosts it may reach. Getting dependencies is a separate declared command (for example `restore`), and `build` and `test` run with no network (`--no-restore`). Code that a package brings in then runs where it cannot send anything out.
    - On a server, the deployment names a registry mirror or caching proxy that it controls. By default, commands may reach only that. A public registry needs an explicit grant on the command, and the compiler warns about it. Only the mirror can limit a registry to downloads, because a proxy that tunnels HTTPS cannot see the HTTP method.
    - The sandbox has no DNS resolver. Its only route out is the egress proxy, which resolves names itself and lets through only `CONNECT` to allowed host names on port 443. Direct IP addresses, private address ranges and the cloud metadata address (169.254.169.254) are refused, and every connection is logged. An allow-list that left DNS open would leak data hidden in the names a command looks up.
    - Install scripts are turned off where the tool allows it, for example `npm ci --ignore-scripts`. That is defence in depth only: malicious packages now also run when imported, so the boundary is the first bullet.

14. **AgentOS never reaches a root container runtime.** Access to a root Docker socket is as good as root on the host, and a deployment that offers one is refused at start.
    - **On a server:** commands run on a separate sandbox host or VM used for nothing else, which AgentOS reaches over an authenticated connection. There, rootless Podman starts each execution's containers in their own user ID range (`--userns=auto`), so two executions never share a user namespace. Containers that one rootless user starts would otherwise share one, and could attack each other through it.
    - **On one person's machine:** Docker Desktop or Podman's machine, whose VM is the boundary, under the warning of decision 12.
    - `ICommandSandbox` hides which of these is used, so changing hosts changes neither the kernel nor AOL.

15. **A workspace is kept for a short review window, then deleted.**
    - **Retention class:** Execution (Context OS §8.1). The workspace is kept while the execution runs, then for a review window, 7 days by default and at most 30 as the deployment sets it. Then it is deleted. The patch artifact and the recorded command results follow normal artifact and journal retention.
    - **Who may read it:** the callers who may read the execution's artifacts. No agent ever reads another execution's workspace. Operators have no standing access; reading a workspace for support takes a time-bounded, audited grant.
    - **Erasure:** a workspace can be changed, so it is truly deleted, not crypto-shredded. A patch artifact that holds personal data is erased like any other artifact (CX-13).

16. **Five further safeguards.**
    - **Secrets are left out when copying in.** Copying in leaves out what the repository's `.gitignore` ignores, plus a deny list that is on by default: `.env*`, `*.pem`, `*.pfx`, `*.key`, `id_*`, `.npmrc`, and `nuget.config` files with credentials. An application must name an exception for each file it truly needs.
    - **A patch is scanned before it is published.** The scan looks for strings that look like secrets, and for changes to files that run during a build: build scripts, CI workflows and package scripts. Each finding is flagged to the person who reviews the patch. The patch is not refused, because that person decides.
    - **Paths are opened, not just checked.** File operations run inside the sandbox, or through a helper that opens every path relative to the workspace and cannot leave it (`openat2` with `RESOLVE_BENEATH` on Linux). They never use plain file calls on the host, where a link swapped in between the check and the open would escape decision 9.
    - **A disk limit must hold, or nothing starts.** A size limit on a container volume is not enforced on every storage driver: overlay storage needs XFS project quotas, or a volume of fixed size. The backend checks at start that the limit is enforced, and refuses to run commands if it is not.
    - **Images are pulled by the runtime only.** They come from a registry the deployment allows, pinned by digest. A command never pulls an image.

## Amendment to RT-10 (Runtime §8.6)

The isolation table puts "run this generated code" under T2 (micro-VM). This ADR runs model-requested commands in a T1 container, hardened as in decision 6, as the default first backend. A tenant or environment policy may still require T2, and decision 1 leaves room for that backend behind the same port. The security review accepted this on the terms of decision 12: on a server, or wherever tenants share a deployment, the T1 container runs under gVisor, and a normal container is allowed only on one person's own machine. RT-10 stays Proposed until this ADR is accepted.

## Alternatives considered

- **A restricted process on the host as the main backend (rejected).** It is fast and needs nothing installed, but its isolation is weak and different on each operating system, and it is hard to cut off the network on Windows. It stays a development-only backend (decision 1).
- **A micro-VM first (not now).** It is the strongest isolation, but it needs Linux with KVM and is heavier to run, which would keep the feature away from most first users. It is a later backend behind the same port.
- **A remote sandbox service first (not now).** Nothing would need isolating locally, but code and data would leave the customer's machine and depend on a third party. It is a later backend.
- **Mounting the user's folder (rejected).** It is simpler, but the agent would change the user's files directly, outside any review, and a mistake could not be undone. Copy in and diff out keeps every change reviewable (decision 3).
- **Letting the model write shell commands (rejected as the default).** It is the most flexible, but it puts the whole shell in the model's hands, so admission could not tell a test run from anything else. Declared commands keep admission meaningful, and an application that truly needs a shell must declare one (decision 4).

## Consequences

- A coding assistant can be built on AgentOS: its agent reads, edits, builds and tests code, and a person reviews the patch.
- To run commands, a server needs a separate Linux sandbox host with rootless Podman and gVisor (decisions 12 and 14). One person's machine needs Docker Desktop or Podman, which on Windows means WSL2, and runs with weaker isolation and a warning. A host without either can still run every application that declares no workspace.
- AOL gains workspace and command declarations, a `run` verb and three action keys. The compiler gains checks for them, for example a command whose workspace is not declared, or a free shell, which gets a warning.
- The journal gains command intents, results and file writes. Recorded output is bounded by decision 8, so the journal's growth is bounded.
- Each command starts a container, which takes about a second. A container kept warm for each workspace is a later optimization behind the same port.

## As built

### Slice 2: the sandbox port and the container backend

`ICommandSandbox` has one backend, `ContainerSandbox`, which uses Docker. Only `aos run --local --sandbox <file>` starts it; the API and server hosts offer no commands. The owner accepted the risk of this slice on 2026-12-30 for one person's development machine, with sample projects, no customer data and no network.

**What the decisions left open:**

- **The journal has three marks, not two (decision 5).** The admitted request, a mark that the command started, and its result. Without the middle one, a run that resumes could not tell a command that never started, which is safe to start, from one that was cut off, which must not run again.
- **How the disk limit is enforced (decision 16).** The workspace is an ext4 file system in a file of exactly the declared size. At start the backend makes a 16 MB one and writes past its end, and refuses to run anything if that works.
- **A helper container with one extra right.** Attaching that file as a disk needs the right to manage loop devices (`SYS_ADMIN`, `MKNOD`, and access to loop devices). The runtime gives it to a short-lived container of its own, which has no network, runs a fixed script and opens no file of the workspace. The containers that run commands, and the one that fills the workspace, never have it.
- **How a folder is listed.** Git reads the `.gitignore` files, but against an empty repository of the runtime's own, because the folder's own git configuration can name a program for git to start. Links in a folder are left out.
- **A workspace that goes missing** after a command used it is refused. A fresh copy in its place would hide that earlier changes are gone.

**What differs from the decisions for now:**

- **Podman (decision 1)** is not supported yet.
- **Server mode (decisions 12 and 14)** checks for gVisor and for a container tool without root, and its isolation is tested under gVisor in CI. But a container tool without root cannot attach the fixed-size disk, so a real server is refused at start until slice 6 brings the separate sandbox host. It fails closed.
- **The review window (decision 15)** is not built. The workspace is deleted when the execution ends, because nothing can read it before slice 4. The workspace of an execution that was cut off stays until it is resumed and ends, or for 30 days.
- **The reason a command was killed** is not always known. Docker sometimes does not say that the memory limit was the reason, and under gVisor it may not say so either. The result is then exit code 137, and the answer says that this usually means the memory limit.
- **The time and CPU charge (decision 11)** is not built. The disk and time limits hold.

**Timings (decision 12).** Measured on 2026-12-29 by the `Sandbox timing` workflow ([run 52632222669](https://github.com/ObaidulKabir/AgentOS/actions/runs/52632222669)): `dotnet build` and `dotnet test` of `tests/AgentOS.Language.Tests` on a GitHub runner, without network. It is one run, so the numbers are approximate.

| Container | Copy in | Build | Test | Build again |
|---|---|---|---|---|
| Normal (runc) | 11.1 s | 4.2 s | 2.9 s | 4.1 s |
| gVisor (runsc) | 16.4 s | 7.5 s | 5.8 s | 7.6 s |

gVisor takes about twice as long for a build or a test, which here is about 3 seconds more for each.

## Security review

The four questions this ADR first left open were answered by the [security review](../reviews/0058-sandbox-security-review.md), which the owner accepted on 2026-12-24:

1. **Is a hardened container enough?** Not on a server, or wherever tenants share a deployment: there it runs under gVisor (decision 12).
2. **How does a build reach a registry?** Per command, through a mirror by default on servers, with no DNS in the sandbox (decision 13).
3. **How does AgentOS reach the container runtime?** Never through a root socket. On servers, a separate sandbox host with rootless Podman (decision 14).
4. **How long is a workspace kept?** For the execution plus a review window of 7 days by default, readable only by the execution's readers (decision 15).

The review also found the five safeguards of decision 16. Its threat model and sources are in the review.

## Acceptance criteria for the build

From `AOS-REQ-ISOLATED-COMMANDS`:

- Given a declared command and an agent allowed to run it, when the model calls the tool, then the command runs in the workspace, and its exit code and cut output are the tool's result and are journaled.
- Given a command the application does not declare, or an agent with no rule allowing it, when the model asks to run it, then it is refused at admission and nothing runs.
- Given a command that tries to read outside the workspace or reach a host it does not declare, then the attempt fails, and the host and other executions are unaffected.
- Given a running command that passes its time limit, then it is stopped, and the result records that it was stopped.
- Given a quality gate whose criterion names a command's result, then the gate's verdict cites the recorded exit code and output as its evidence.

From `AOS-REQ-WORKSPACE-FILES`:

- Given a declared workspace and an agent allowed to read it, when the model lists, reads or searches files, then it gets the content of files inside the folder, as untrusted data.
- Given a path that leaves the workspace (`..`, an absolute path or a link that points outside), when the model asks for it, then it is refused and nothing outside is read or written.
- Given an agent allowed to write, when the model edits a file, then the write is admitted as `write.internal` and journaled with the file's hash before and after, and a run that resumes never writes it twice.
- Given a file that changed after the agent read it, when the model sends an edit made from the old content, then the edit is refused and the file is unchanged.
- Given `require approval` on writes, when the model edits a file, then nothing is written until a person holding the role approves it.

## Suggested slices

Every slice is High risk and waits for the owner's risk approval.

1. **Declarations and admission:** AOL workspace and command declarations, the `run` verb, the three action keys, compiler checks, and admission that refuses undeclared or unallowed commands and bad parameters. No sandbox yet.
2. **The sandbox port and the container backend:** the `run_command` tool, the journal and resume rules, limits, stopping at the time limit, and an outside-read test. Also copying in with the deny list, the check that the disk limit holds, and gVisor on servers, with the build and test timings recorded (decisions 12 and 16).
3. **File tools:** list, read, search and edit, with confinement to the workspace through a helper that opens paths beneath it (decision 16), the base hash on writes, the write journal, and approval on writes.
4. **Patch out and gate evidence:** the diff artifact and its scan for secrets and build-file changes (decision 16), and gate criteria that cite recorded command results.
5. **The egress proxy:** declared hosts per command, the registry mirror, no DNS in the sandbox, private ranges and the metadata address refused, and each connection logged (decision 13).
6. **Stronger backends and the separate sandbox host:** the authenticated connection to a separate sandbox host with rootless Podman and a user ID range per execution (decision 14), then a micro-VM and a remote sandbox, behind the same port.
