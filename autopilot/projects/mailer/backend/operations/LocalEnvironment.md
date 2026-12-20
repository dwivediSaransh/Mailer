# Local Environment Startup Smoke (MLR-0017)

## Scope

- `services/mailer/scripts/local-smoke.ps1` — startup smoke for the private local compose fixtures.
- `autopilot/projects/mailer/backend/operations/LocalEnvironment.md` — this document.

Gate: `LOCAL_ENTRY`. Local fake/mock only. This story does not change application code, the ledger, or any other module.

## Prerequisites

- Docker Engine or Docker Desktop with the Docker Compose v2 plugin. Verified here: Docker 29.9.2, Compose v5.6.1.
- The three fixture images must already exist locally:
  - `postgres:16-alpine`
  - `axllent/mailpit:v1.35.1`
  - `softwaremill/elasticmq-native:1.7.1`

  If an image is missing, pull it explicitly before running:

  ```powershell
  docker compose -f services/mailer/compose.yaml -p mailer-local pull
  ```

  The smoke script never pulls, installs, starts, or repairs Docker/Compose; it fails with a clear message if the daemon or an image is unavailable.
- Loopback ports: PostgreSQL 5432, Mailpit SMTP 1025, Mailpit UI 8025, ElasticMQ 9324 (compose defaults). If a port is already bound on this host, pass non-default flags; the script never kills a host listener.

## Usage

Run from the repository root or `services/mailer`:

```powershell
cd services/mailer
.\scripts\local-smoke.ps1
```

Default behavior: start the `mailer-local` project, verify it, then tear it down with `down --volumes --remove-orphans`, discarding the disposable database.

On this host, port 5432 is occupied by an unrelated listener, so the verified invocation used explicit loopback ports:

```powershell
.\scripts\local-smoke.ps1 `
  -PostgresPort 55433 `
  -MailpitSmtpPort 11026 `
  -MailpitUiPort 18026 `
  -ElasticmqPort 19325 `
  -LogPath C:\temp\mlr-0017-smoke.log
```

Options:

- `-KeepRunning` — leave the project running after a successful smoke (default is teardown).
- `-PostgresPort`, `-MailpitSmtpPort`, `-MailpitUiPort`, `-ElasticmqPort` — loopback port overrides (0/compose default).
- `-DatabaseUser`, `-DatabaseName` — PostgreSQL readiness user/database (defaults `mailer`, `mailer`).
- `-LogPath` — log file (default: timestamped file under `%TEMP%`).

Exit codes: `0` success; `3` smoke failure (including occupied ports, missing daemon/image, verification failure, or failed teardown); teardown runs automatically after a failure unless `-KeepRunning` is used.

## What the script verifies

1. `docker` and Compose v2 are available and the Docker daemon is reachable.
2. All images declared by `compose.yaml` exist locally (`docker compose config --images` + `docker image inspect`); no implicit pull.
3. Each requested loopback port is free; if not, it names the port, the matching parameter, and exits without touching the host listener.
4. Starts only the compose-scoped `mailer-local` project with `services/mailer/compose.yaml`.
5. All three containers are running and PostgreSQL is `healthy` (compose healthcheck).
6. PostgreSQL accepts connections (`pg_isready`) and answers `SELECT 1` on the disposable database.
7. Mailpit SMTP accepts TCP and its HTTP UI/API returns `200`.
8. ElasticMQ answers the SQS `ListQueues` request with `200`.
9. A private SMTP message from `smoke@local.invalid` to `smoke@example.invalid` with a unique subject is delivered; the Mailpit message count increases by exactly one, proving the fixture works end to end rather than only that a process is up.
10. Teardown uses `docker compose -f <compose> -p mailer-local down --volumes --remove-orphans`, then asserts no containers remain in that project. It never runs `docker system prune`, touches other projects, or kills host processes.

## Safety and boundaries

- Only the `mailer-local` compose project and the declared compose file are operated on.
- All published ports are loopback-only (from `compose.yaml`); fixtures use `.invalid` addresses and no real recipients, credentials, or providers.
- The database is disposable: the default run removes the project containers and volumes.
- Real SES, DNS, live Mailer API/worker behavior, and real delivery are outside this smoke and untested here.

## Verification evidence (actual runs)

Environment: Windows PowerShell 5.1, Docker Desktop 29.9.2, Compose v5.6.1, host port 5432 occupied by an unrelated listener (PID 9824).

Success (explicit loopback ports, log preserved outside the repo):

```powershell
cd C:\Projects\Mailer\services\mailer
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\local-smoke.ps1 `
  -PostgresPort 55433 -MailpitSmtpPort 11026 -MailpitUiPort 18026 -ElasticmqPort 19325 `
  -LogPath C:\Users\DELL\AppData\Local\hermes\cache\scratch\mlr0017-smoke-final3.log
```

Result: exit `0`. The log contains 9 `PASS` lines covering images present, containers running with PostgreSQL healthy, PostgreSQL ready and `SELECT 1` succeeding, Mailpit SMTP/HTTP reachable, ElasticMQ `ListQueues` reachable, a private SMTP delivery (mailbox count `0 -> 1`), the private-fixture boundary, and scoped teardown removing the project and its volume. Final log line: `SMOKE PASS`; `docker compose ... ps` after the run returned no containers.

Boundary/negative test (default ports, expecting refusal because 5432 is occupied):

```powershell
.\scripts\local-smoke.ps1 -LogPath C:\Users\DELL\AppData\Local\hermes\cache\scratch\mlr0017-negative2.log
```

Result: exit `3` with `Port 5432 (PostgreSQL) is already in use on 127.0.0.1. Choose another loopback port with -PostgresPort; the smoke never kills a host listener.` The host listener on 5432 (PID 9824) was still present afterward, and the failure-path teardown restored the machine without starting the stack.

`git diff --check` on the working tree: exit `0`, no whitespace errors in the changed files. (It also reports pre-existing LF/CRLF warnings for `autopilot/projects/mailer/backlog/MASTER_ISSUES.csv` and `_EPIC_MANIFEST.md`, which are outside this story's scope and were not modified by it.)

## Known gaps / untested

- Local fixture evidence only: no real SES, DNS, live Mailer app/worker, or real delivery.
- Mailpit and ElasticMQ have no Compose healthchecks; readiness is proven by functional probes (SMTP delivery, SQS `ListQueues`), not container `health` status. PostgreSQL uses its compose healthcheck.
- Tested with Windows PowerShell 5.1 and Docker Desktop 29.9.2; other shells/OS/Compose versions are untested.
- The default ports require a host where 5432/1025/8025/9324 are free; this host requires the documented overrides.