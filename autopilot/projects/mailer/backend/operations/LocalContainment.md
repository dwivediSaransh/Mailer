# Local Fixture Containment and Logging (MLR-0028)

Parent V3: 12.16 (3/3). Priority: P0. Wave: W1a. Target role: A06.

## Scope

- `services/mailer/scripts/assert-local-safety.ps1` — local fixture containment and logging assertion gate.
- `autopilot/projects/mailer/backend/operations/LocalContainment.md` — this record.

Gate: `LOCAL_ENTRY`. Local fake/mock only. This story does not change application code,
the ledger, or any other module.

## What the script verifies

`assert-local-safety.ps1` runs five phases and records the exact command, output and
exit code of each in a log (default: timestamped file under `%TEMP%`):

1. **Preflight** — repository root (`services/mailer`), approved .NET SDK 11.0.101
   (`global.json`), and built host assemblies. If the assemblies are missing it builds
   `tests/Mailer.Tests/Mailer.Tests.csproj` (skip with `-SkipBuild`, which then fails
   closed).
2. **Static configuration** — both `appsettings.Development.json` files must declare
   `RuntimeMode=Local`, a loopback/RFC1918/ULA `SmtpHost`, a synthetic sender, and
   synthetic recipients only. Every `appsettings*.json` under `src/` is scanned for
   non-empty `Mailer:Ses:Region`, `AccessKeyId`, `SecretAccessKey` or `SessionToken`
   and for real mail domains. Allowed synthetic domains are `example.com/net/org/edu`,
   `.invalid`, `.localhost`, `.example`, and two-label `.test`.
3. **Private ports** — every published port in `compose.yaml` must bind `127.0.0.1`;
   wildcard, plain, or public host binds are rejected. A compose file with no
   parseable port mappings fails closed.
4. **Negative/positive fixture smoke** — runs the built composition roots with
   temporary fixtures and asserts the real gates refuse before any transport:
   - API with public SMTP host (`smtp.example.com`) must exit non-zero, must not
     print `Now listening on`, and must print the nonlocal-endpoint rejection.
   - Worker with SES credentials must exit `2`, must not print
     `Mailer.Worker host starting`, and must print the SES-credentials rejection.
   - Worker with a non-synthetic recipient (`ceo@ceo`) must exit `2` and must print
     the synthetic-address rejection.
   - API with a safe fixture must answer `GET /health` with `200` on
     `127.0.0.1` and log the loopback host, synthetic recipient count, and
     `news@example.com` sender; the process is stopped after the health check.
5. **Log containment scan and network containment record** — scans the captured
   fixture output for real mail domains, AWS access-key ID patterns, private-key
   blocks, and credential assignments (`password`/`secret`/`token`/`accessKeyId`).
   Then, if the `mailer-local` compose project is running, reads the actual published
   host binds with `docker compose port` and requires loopback; otherwise it records
   that live observation was skipped.

Exit codes: `0` passed; `1` policy/config violation; `2` precondition/tooling failure
(fail closed); `3` fixture smoke failure; `4` internal error.

This script is a **configuration/fixture assertion gate, not a firewall**. It never
opens, closes, or modifies firewall rules and does not replace host or network
controls. A passing script does not prove egress is blocked.

## Usage

Run from the repository root or `services/mailer`:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\services\mailer\scripts\assert-local-safety.ps1
```

Optional `-LogPath <file>` to keep the transcript, and `-SkipBuild` to require an
already-built test output. Tested with Windows PowerShell 5.1 and .NET SDK 11.0.101.

## Network containment (actual record)

Containment basis recorded by the gate: `compose.yaml` publishes exactly four
fixture ports, all on `127.0.0.1`:

| Service | Container port | Host bind |
| --- | --- | --- |
| postgres | 5432 | 127.0.0.1:${POSTGRES_HOST_PORT:-5432} |
| mailpit | 1025 (SMTP), 8025 (HTTP UI/API) | 127.0.0.1:${MAILPIT_SMTP_PORT:-1025}, 127.0.0.1:${MAILPIT_UI_PORT:-8025} |
| elasticmq | 9324 | 127.0.0.1:${ELASTICMQ_PORT:-9324} |

The services share a dedicated compose-scoped bridge network (`mailer-local`), so
fixture ports are not reachable from other hosts or the public internet. The database
is disposable and the default local smoke tears the project down with volumes.

**Live observation was not performed in this run.** The gate attempted
`docker compose -p mailer-local ps`; the Docker Desktop engine pipe
(`//./pipe/dockerDesktopLinuxEngine`) was unavailable, so the command exited `1`
and the script logged `live listener observation skipped`. This is recorded rather
than claimed as a live bind check. No firewall rule was read or modified. Actual
host/network egress filtering is a separate control outside this gate; the compose
loopback bind and the dedicated bridge network are the containment basis for the
local fixtures.

MLR-0017 previously ran the same compose fixtures successfully (explicit loopback
ports, private SMTP delivery, scoped teardown). This story does not re-run Docker;
its evidence is static plus real host-process fixtures.

## Logging and fixture hygiene

- Fixtures use `example.com`/`example.net` addresses and the placeholder `ceo@ceo`;
  no real recipients, customer content, credentials, or tokens appear in the
  script, logs, or this record.
- The negative worker SES fixture uses placeholder values `AKIAEXAMPLE` and
  `secret-not-resolved`; the gate error names the configuration problem without
  echoing the values.
- The log scan fails the gate if fixture output contains a real mail domain, an AWS
  access-key ID, a private-key block, or a credential assignment. The captured
  output is stored in the log and in a separate fixture log under `%TEMP%`.
- The API composition root reports a public-host refusal as an unhandled exception
  (non-zero exit, message on stderr); the worker catches the validation failure and
  exits `2`. Both are process-level refusals before any transport. The differing
  exit shape is pre-existing composition-root behavior, not changed by this story.

## Verification evidence (actual runs)

Environment: Windows PowerShell 5.1, .NET SDK 11.0.101, Docker Desktop 29.9.2
(engine not reachable during this run), checkout at feature/mailer-core.

Build:

```powershell
dotnet build services/mailer/tests/Mailer.Tests/Mailer.Tests.csproj --nologo -v:q
```

Result: `Build succeeded. 0 Warning(s) 0 Error(s)` (7.5 s), exit `0`.

Gate:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\services\mailer\scripts\assert-local-safety.ps1 `
  -LogPath C:\Users\DELL\AppData\Local\hermes\cache\scratch\mlr0028-safety.log
```

Result: exit `0`. The log records:

- `PASS static configuration checked (3 appsettings files)`.
- `PASS compose.yaml has 4 published port mappings, all bound to 127.0.0.1`.
- Negative API public SMTP: non-zero exit, stderr
  `Mailer local transport validation failed: SmtpHost 'smtp.example.com' is a public or nonlocal endpoint...`,
  no listening line.
- Negative worker SES credentials: exit `2`, stderr
  `... SES credentials are configured ...`, no worker-start line.
- Negative worker non-synthetic recipient: exit `2`, stderr
  `... Recipient 'ceo@ceo' is not a synthetic fixture address ...`.
- Positive API safe fixture: `/health` returned `200`; log shows
  `SMTP 127.0.0.1, 2 synthetic recipient(s), sender news@example.com`
  and `Now listening on: http://127.0.0.1:<ephemeral>`.
- `PASS log scan: no real mail domains, AWS key IDs, private key blocks or credential assignments in fixture output`.
- Network section: `docker compose ... ps` exit `1` (engine pipe unavailable),
  `mailer-local compose project is not running; live listener observation skipped.`
- Final line: `GATE PASSED: static configuration, private ports, negative/positive fixture smoke and log containment checks succeeded.`

Predecessor gate tests (unchanged source, re-run with rebuilt assemblies):

```powershell
dotnet test services/mailer/tests/Mailer.Tests/Mailer.Tests.csproj --nologo --filter "FullyQualifiedName~LocalHostGuardTests"
```

Result: `Passed! - Failed: 0, Passed: 20, Skipped: 0, Total: 20`, exit `0`.

`git diff --check` on the working tree: exit `0`, no whitespace errors in the changed
files (pre-existing LF/CRLF warnings for unrelated backlog CSVs are outside scope).

## Known gaps / untested

- Local fixture evidence only: no real SES, DNS, live Mailer app/worker, or real
  delivery.
- Live listener observation was not performed because the Docker engine was not
  reachable; the script records that skip explicitly. The compose loopback binding
  is verified statically.
- The script is not a firewall and does not prove host egress filtering; host/network
  policy is a separate control.
- The API negative fixture surfaces as an unhandled non-zero exit rather than a clean
  exit code; behavior is pre-existing and unchanged by this story.
- Tested with Windows PowerShell 5.1, .NET SDK 11.0.101, and this checkout; other
  shells/OS/.NET versions and a reachable Docker engine live path are untested here.