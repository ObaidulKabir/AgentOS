# Upgrade and rollback guide

Agent OS database migrations are **forward-only** (ADR-0054, `db/migrations/README.md`). Down-migrations are not maintained.

An upgrade is always: **stop the server → back up PostgreSQL → run the new image's one-shot `migrate` command → start the new server**. A rollback is restoring that backup and starting the previous server image.

The commands below use `infra/compose.yaml`. Replace the Compose commands with your orchestrator's equivalent (such as Kubernetes `Job` + `Deployment`) if you do not use Docker Compose.

## Changes that can stop an application

Check your AOL files for these before you upgrade. They are listed until the release after the one that brings them. All of these came with v0.2.0.

| Change | What to do |
|---|---|
| **A rule for one tool is now enforced.** `allow call X`, `deny call X` and `require approval call X` only gave a warning before. Now `deny call X` refuses the call, and `require approval call X` makes it wait | Check that each such rule says what you want. After an approval, the tool gets that one call, with the arguments the approver saw |
| **A `deny` or `require approval` rule about tools that would not protect now stops the application from starting.** Before, it only gave a warning. This is a rule with `tools with effects …`, one in an agent's `profile`, or one that the agent loses to another rule for the same action | The message names the rule. Write `deny tools`, or one `deny call X` for each tool, in the agent's own `autonomy` |
| **A `run`, `read` or `write` rule must name something that is declared** (`AOL3046`). Before, `deny run Shell` compiled without a command called `Shell`, and denied nothing | Correct the name, declare the [command or workspace](../language/aol-reference.md#workspaces-and-commands), or remove the rule |
| **An argument of `accept` must be the output of another work item, or the application's only input without a default** (`AOL3048`). Before, fixed text, an input with a default and the item's own output compiled too | Write fixed text into the evaluator's rubric. For the item's own draft, use `subject` in the contract |
| **An `outcome` must be the output of a work item** (`AOL3047`) | Write `outcome report = compose.output` |
| **A work item now waits for every item whose output its `accept` reads.** Two items that wait for each other are refused as a cycle (`AOL3005`) | Remove one of the two references |
| **A work item now receives every input its arguments name.** Before, it was sent only the first one, so its model calls were shorter | Check the application's `tokens` and `money` limits |
| **A package that is built again gets a new identity**, because the compiler's version changed. A server does not resume an unfinished execution with it (`409`) | Keep the package you have until its executions have finished. Packages built by v0.1.0 still run |
| **A refused tool call no longer fails the step.** The model is told that the call was refused and that nothing was sent, and it can go on | Nothing, unless you relied on the run failing. A denied tool is also no longer offered to the model |
| **The key a tool receives has changed.** It is now 64 characters, and differs between executions. Before, it was `tool:<turn>:<request id>`, and two executions could send the same key | Nothing, unless a tool reads meaning from the key. A read that was cut off by the upgrade is sent again with the new key |
| **A tool call has one more event**, `Capability.InvocationStarted`, and an approval event of a tool call no longer has a `commandHash` | Change a program that counts events or reads that hash |
| **An answer must now fit its declared type.** When a capability returns anything but `Text`, the model is told the type and has to answer with JSON that fits it. Before, any text was published under the type's name. An application that declares a type and gets prose now fails after two more tries, and publishes nothing | Choose one. Keep the type, and take layout instructions out of the agent's `role`: the model then answers in that shape. Or declare `-> Text`, and the answer is published as before. `aos check` lists the work items that are checked |
| **`aos check` refuses types and arguments that it accepted before**: a field that does not exist, such as `read.output.totl`; an argument that calculates with a result; a field named twice; a `where` rule that nothing can meet; and a result type with a `Ref` or a `Map` whose keys are not text | The codes AOL3049 to AOL3053 name the place. The [reference](../language/aol-reference.md#aol3049) says how to correct each. A package built earlier still runs, with a warning |
| **A judge reads a typed result as text with a heading for each field.** Its calibration record was made with the subject as the model wrote it | Compare the subjects in your gold set with what `aos run` prints for the result. If they differ, change the set and [calibrate again](calibration.md). That makes one model call for each example |
| **An event of a typed result holds JSON**, and has the new field `"format": "json"` | Change a program that reads the content of `Artifact.Published` as prose |

An execution that is running during the upgrade goes on. A step that had begun is finished by the old rule, and its answer is not checked. If a later step names one field of such an answer, the execution fails and says so: start a new one.

A tool call that waited for approval before the upgrade can still be decided, but its arguments are not known. If it is approved and it writes, it is held for review and not sent. You can decide such calls before you upgrade.

Never run an old server beside a new one on the same database. An old server does not send a write that a person approved on the new one, and holds it for review.

The migrations add columns that may be empty. Results and tool calls from before the upgrade can still be read.

To see the messages without a server, run `aos check` on each file, then run the application once with `aos run --local` and a recording.

## Before you upgrade

1. Read the target release's release notes, and [the changes that can stop an application](#changes-that-can-stop-an-application).
2. Confirm you have enough free disk space for a full `pg_dump` backup of the `agentos` database.
3. Record the currently running image tag or digest so you can roll back to the exact previous build:
   ```bash
   docker compose -f infra/compose.yaml images api
   ```

## Upgrade steps

### 1. Stop the API server

Stop `api` so no new executions or events are written while you take the backup and apply migrations. Keep `postgres` running.

```bash
docker compose -f infra/compose.yaml stop api
```

### 2. Back up PostgreSQL and verify the dump

Take a custom-format backup from the running `postgres` container and verify it is readable before touching the schema:

```bash
mkdir -p backups
BACKUP="backups/agentos-$(date -u +%Y%m%dT%H%M%SZ).dump"
docker compose -f infra/compose.yaml exec -T postgres \
  pg_dump -U postgres -d agentos --format=custom > "$BACKUP"

# Verify the archive is valid and non-empty
docker compose -f infra/compose.yaml exec -T postgres \
  pg_restore --list < "$BACKUP" | head -n 20
```

Do not continue if `pg_dump` or `pg_restore --list` fails.

### 3. Pull (or build) the new release image

Update the image tag in your Compose override or environment to the target release (for example `ghcr.io/<owner>/agentos-api:X.Y.Z`), then pull it:

```bash
docker compose -f infra/compose.yaml pull migrate api
```

### 4. Run database migrations before starting the new server

Run the one-shot `migrate` command with the **new** image. It applies every missing migration and exits `0` (running it twice is safe and changes nothing the second time):

```bash
docker compose -f infra/compose.yaml run --rm migrate
```

If `migrate` exits non-zero, **do not start the new server** — follow the rollback steps below.

### 5. Start the new server and verify health

```bash
docker compose -f infra/compose.yaml up -d --no-deps api
```

Confirm both health endpoints return `200`:

```bash
curl -sf http://127.0.0.1:8080/health/live
curl -sf http://127.0.0.1:8080/health/ready
```

`/health/live` and `/health/ready` both return `{"status":"ok"}` with `200 OK`, and need no token. When the database does not answer, `/health/ready` returns `{"status":"unavailable"}` with `503`.

---

## Rollback steps

Use this procedure if `migrate` fails or if the new server does not pass health and smoke checks after an upgrade.

### 1. Stop the new API server

```bash
docker compose -f infra/compose.yaml stop api
```

### 2. Restore the pre-upgrade PostgreSQL backup

Drop the migrated `kernel` schema and restore the dump taken in step 2:

```bash
docker compose -f infra/compose.yaml exec -T postgres \
  psql -U postgres -d agentos -v ON_ERROR_STOP=1 -c "DROP SCHEMA IF EXISTS kernel CASCADE;"

docker compose -f infra/compose.yaml exec -T postgres \
  pg_restore -U postgres -d agentos --exit-on-error < "$BACKUP"
```

### 3. Start the previous server image

Set your image tag/digest back to the previous release you recorded before the upgrade, and start `api` directly (without running the newer image's `migrate`):

```bash
docker compose -f infra/compose.yaml up -d --no-deps api
```

### 4. Verify health and recovered state

```bash
curl -sf http://127.0.0.1:8080/health/live
curl -sf http://127.0.0.1:8080/health/ready
```

Confirm `/health/ready` returns `200` (`{"status":"ok"}`) and that pre-upgrade executions are readable.
