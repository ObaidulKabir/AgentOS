# Run Agent OS on one machine

This runbook takes a clean machine to a running Agent OS server and the Market Brief demo. In the demo, a development identity provider issues a token, the server starts Market Brief over HTTPS, and you read its events until the brief is finished. Model answers are recorded, so the demo calls no model and costs nothing. This is the single-machine setup of ADR-0054 (AOS-REQ-SINGLE-MACHINE-TOPOLOGY).

It takes about 15 minutes, most of it the first image build and downloads.

## What you need

- Docker Desktop on Windows or macOS, or Docker Engine with the Compose plugin on Linux. Compose 2.24 or later.
  - On Windows, Docker Desktop runs on WSL 2. If it reports that it cannot start, run `wsl --update` and start it again.
- Git, unless you start from a release's source code (step 1).
- 4 GB of free memory and 5 GB of disk.
- Internet access the first time, to download the base images. The demo itself needs none.

You need no .NET SDK: the image is built inside Docker, or you use a release's published image.

## 1. Get the code

```powershell
git clone https://github.com/ObaidulKabir/AgentOS.git
```

```powershell
cd AgentOS
```

### Or start from a release, without building

Download the source code of a release from its GitHub Release page, for example [v0.1.0 (.zip)](https://github.com/ObaidulKabir/AgentOS/archive/refs/tags/v0.1.0.zip), extract it, and open a terminal in the extracted folder, such as `AgentOS-0.1.0`. The Compose files need the `infra` folder from it, not only `compose.yaml`.

Then pull that release's published server image, and give it the name the Compose files use. Use the same version as the source code:

```powershell
docker pull ghcr.io/obaidulkabir/agentos-api:0.1.0
```

```powershell
docker tag ghcr.io/obaidulkabir/agentos-api:0.1.0 agentos-api:local
```

In step 3, write `--no-build` instead of `--build`, so Compose uses that image instead of building one.

## 2. Choose a database password

The Compose files read it from the environment and never store it. Any value will do for a local trial:

```powershell
$env:POSTGRES_PASSWORD = "choose-one"
```

On macOS or Linux, use `export POSTGRES_PASSWORD=choose-one`.

## 3. Start the server with the demo setup

```powershell
docker compose -f infra/compose.yaml -f infra/compose.demo.yaml up --build -d api
```

If you started from a release in step 1, write `--no-build` there instead of `--build`.

This starts, in order:

1. PostgreSQL.
2. The one-time migration, which creates the database schema.
3. The certificate step, which makes a development certificate valid for 30 days. It keeps one that is still valid.
4. The development identity provider.
5. The server. It answers HTTPS on port 8443 of this machine, and plain HTTP on port 8080 inside the Compose network only.

Check that it is up:

```powershell
docker compose -f infra/compose.yaml -f infra/compose.demo.yaml ps
```

`api` and `idp` show as running, and `migrate` and `certs` as exited (0).

## 4. Run the demo

```powershell
docker compose -f infra/compose.yaml -f infra/compose.demo.yaml run --rm demo
```

The script prints each step and ends with `demo: Market Brief completed`:

```text
demo: the server is ready on HTTPS
demo: got a token from the development identity provider
demo: a token sent over plain HTTP from another container is refused (400)
demo: a request without a token is refused (401)
demo: started Market Brief as execution brief-…
demo: events: Execution.Started … Quality.GateDecided … Execution.Completed
demo: Market Brief completed
```

It exits with code 0 only when the execution completed.

## 5. Look at it from this machine

The health endpoints need no token. Copy the development authority out of the volume first:

```powershell
docker compose -f infra/compose.yaml -f infra/compose.demo.yaml cp api:/certs/ca.crt dev-ca.crt
```

Then check both endpoints with it:

```powershell
curl.exe -s --ssl-no-revoke --cacert dev-ca.crt https://localhost:8443/health/ready
```

```powershell
curl.exe -s --ssl-no-revoke --cacert dev-ca.crt https://localhost:8443/health/live
```

Each prints `{"status":"ok"}`. The `--ssl-no-revoke` flag is needed only with Windows' curl: its certificate store checks revocation, and a development authority publishes no revocation list, so the check fails without it. Without `--cacert`, the request is refused, because your machine does not trust the development authority.

## 6. Stop it

Stop it and keep the data:

```powershell
docker compose -f infra/compose.yaml -f infra/compose.demo.yaml down
```

Stop it and delete the database and the certificate:

```powershell
docker compose -f infra/compose.yaml -f infra/compose.demo.yaml down -v
```

## What the demo sets up, and what to change for real use

| Demo | Real installation |
|---|---|
| `infra/demo/idp.json`: a mock identity provider that gives a token to any client | Your OpenID Connect provider, named in your own issuers file (`AGENTOS_ISSUERS`) |
| `infra/demo/issuers.json` and `access.json`: one tenant, `demo`, and one service principal, `dev:demo-runner` | Your tenants, principals, grants and role bindings ([AOL guide, Callers and tokens](../language/aol-guide.md#callers-and-tokens)) |
| Recorded answers (`AGENTOS_RECORDING`) | A providers file (`AGENTOS_PROVIDERS`) and your provider keys in the server's environment |
| A development certificate | Your certificate: put `server.crt` and `server.key` in the `dev-certs` volume, or mount your own folder at `/certs` |

Use only `infra/compose.yaml` for a real installation, with your files mounted. Never use `compose.demo.yaml`, because its identity provider trusts anyone.

## Upgrading

Stop the server, then run the migration of the new version before starting it:

```powershell
docker compose -f infra/compose.yaml run --rm migrate
```

Running the migration again changes nothing.

## If something goes wrong

| What you see | What to do |
|---|---|
| `set POSTGRES_PASSWORD` | Set it in this terminal (step 2) |
| `api` restarts again and again | `docker compose ... logs api` shows the reason, such as a file named in an `AGENTOS_` setting that is missing |
| The demo stops at `the server is not ready` | `docker compose ... logs migrate api`; readiness waits for the database |
| `no token from the identity provider` | `docker compose ... logs idp`; the provider needs the certificate step to have finished |
| `the execution did not complete` | The event list shows where it stopped. `GET /v1/executions/<id>/explanation?workItem=compose` explains a step |

## Record of runs

| Date | Machine | Result |
|---|---|---|
| 2026-12-22 | Windows 11, Docker Desktop 29.9, clean copy of branch `feat/single-machine-https-demo` | Steps 3–6 run in order: demo completed (exit 0); health ready and live 200 with the development authority; upgrade migration reports up to date; smoke test completed (exit 0). Windows curl needed `--ssl-no-revoke`. |
