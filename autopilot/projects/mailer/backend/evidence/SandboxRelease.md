# Local sandbox smoke (MLR-0102)

## Scope

- `services/mailer/scripts/sandbox-e2e.ps1` (new) — repeatable local sandbox smoke: fresh setup,
  full non-incremental build, full local test suite, named crash/restart, suppression, duplicate
  and vertical-slice scenarios, a fail-closed control, hygiene checks and the commit under test.
- `autopilot/projects/mailer/backend/evidence/SandboxRelease.md` (this file).
- Gate: `LOCAL_ENTRY`. Local fake/mock only. Hard dependency MLR-0101 is independently accepted
  Done at revision `704411b2990067edcd598263816d0af488967e7a`; its test file is unchanged at
  HEAD, so the accepted slice still exists.
- This story changes no application code, no ledger, no views, claims or receipts; the shared
  Python workflow owns those. It does not start, create, recreate or prune containers.

## What the smoke does

1. Preflight: `dotnet` equals `services/mailer/global.json` (11.0.101); the solution and test
   project exist and the test project is part of the solution; `docker` exists; the
   `mailer-test-postgres-shared` container exists, carries label
   `com.coefficiant.mailer.shared-test=true`, is `postgres:16-alpine` and is running. A missing,
   mislabeled or stopped container is a hard exit 1 — the script never starts or creates one.
2. Fresh setup: `dotnet restore`, then `dotnet build --no-incremental` so incremental artifacts
   are discarded and every project is recompiled.
3. Full local tests: `dotnet test` over the whole test project with a TRX logger. Every test run
   is attempted; a run fails the gate if it exits non-zero, produces no TRX, or has any Failed
   result. Failures are listed by test name, and the script exits 3 after all runs — a red suite
   is never reported as green.
4. Named scenarios, each with its own TRX and printed contract:
   - vertical slice (MLR-0101): SDK POST -> durable message/recipients/outbox/idempotency/quota
     -> outbox claim -> fake worker -> mock SES -> ledger -> scoped status read; replay claims
     nothing; foreign credential gets 404 without an address leak.
   - crash after a possible handoff: the dispatch is Unknown and quarantined; redelivery does
     not resend or reauthorize.
   - lease recovery/restart: expired and live leases recover on the real store with fencing;
     pre-admission work may be requeued, Accepted/Unknown may not.
   - suppression: policy evaluation and the admission denial for a suppressed recipient.
   - duplicate/idempotency: same key and content replays to the original id with no new
     reservation; the SDK replay returns the same message id; duplicate completion is harmless
     and does not reopen a dispatch.
5. Fail-closed control: a filter matching no tests must not be reported as a pass. On this SDK
   the empty filter exits 0 with zero TRX results, which the script treats as fail-closed; if
   any test matched, it would exit 4 as a script bug.
6. Hygiene: LF endings, no trailing whitespace and no BOM on both scope files;
   `git diff --check` exit 0; and a log scan for `Password=` connection strings or secret-shaped
   assignments. The log path and `git rev-parse HEAD` are recorded in the transcript.

## Environment and current state

- Windows PowerShell 5.1, .NET SDK 11.0.101 (`C:\Program Files\dotnet`, matching
  `services/mailer/global.json`, `rollForward: latestPatch`), projects target `net10.0`.
  The script requires the `dotnet` on PATH to be 11.0.101 and fails closed (exit 1) otherwise; it
  does not relocate the CLI. In a non-interactive shell whose PATH resolves `dotnet` to a
  10.0.401 tool shim, the approved SDK must be first on PATH (see the commands below).
- Pre-provisioned loopback PostgreSQL container `mailer-test-postgres-shared`
  (`postgres:16-alpine`, labeled, running). The test fixture allocates and drops its own database
  per run; no container is created or started and no replacement service is provisioned.
- Container state at 2026-12-25T20:55Z: the pre-provisioned container is ABSENT. The Windows
  Docker CLI has no daemon (neither `docker_engine` nor `dockerDesktopLinuxEngine` pipe exists),
  Docker Desktop is not installed, and the WSL `Ubuntu-24.04` daemon lists no container with that
  name or label. The script therefore exits 1 before any build/test and creates nothing. A
  replacement container was deliberately not created (LOCAL_ENTRY storage policy; the pre-provisioned
  service is the only permitted one).
- NuGet package cache populated. PowerShell 7 and non-Windows shells are untested.

## Commands and actual results

### 1. Full acceptance run (prior run, implementation commit `51e5e8604c6eac439dc5536161a52a5df5a3585a`)

```text
cd C:\Projects\Mailer\services\mailer
powershell -NoProfile -ExecutionPolicy Bypass -File C:\Projects\Mailer\services\mailer\scripts\sandbox-e2e.ps1 `
  -LogPath C:\Users\DELL\AppData\Local\hermes\cache\scratch\mlr-0102-sandbox-e2e-final.log
```

Exit `3`. The script is correct to fail closed: the full suite has one pre-existing failure
outside this story's scope (below). Every named scenario is green. Actual log lines:

```text
[INFO] dotnet: 11.0.101
[INFO] test container: mailer-test-postgres-shared (labeled shared test service, postgres:16-alpine, running)
[INFO] STEP 1/6: fresh setup (restore, then full non-incremental build)
[INFO] PASS restore
[INFO] PASS build succeeded (full non-incremental rebuild)
       Build succeeded. 12 Warning(s) 0 Error(s)   (pre-existing CS1668 MSVC LIB search-path warnings)
[INFO] STEP 2/6: full local test suite (no filter)
[INFO]   FAILED [full suite] exit 1, total=1112 passed=1111 failed=1 skipped=0:
[INFO]     - Mailer.Tests.ArchitectureSchemaTests.Neutral_core_schema_snapshot_is_stable
[INFO] STEP 3/6: named scenarios
[INFO]   observed [vertical-slice (MLR-0101)] total=2 passed=2 skipped=0
[INFO]   observed [crash-after-possible-handoff] total=1 passed=1 skipped=0
[INFO]   observed [lease-recovery-restart] total=14 passed=14 skipped=0
[INFO]   observed [suppression] total=9 passed=9 skipped=0
[INFO]   observed [duplicate-idempotency] total=3 passed=3 skipped=0
[INFO] STEP 4/6: fail-closed control (empty filter must fail, never report a pass)
[INFO]   observed: empty filter exit=0, trx results=0 (fail-closed: no tests executed)
[INFO] STEP 5/6: hygiene and commit context
[INFO]   scope files: LF line endings, no trailing whitespace, no BOM
[INFO]   git diff --check: exit 0 (no whitespace errors)
[INFO]   credential scan: no Password= connection strings or secret-shaped assignments in the log
[INFO]   commit under test: 51e5e8604c6eac439dc5536161a52a5df5a3585a
[INFO] GATE SUMMARY: the following test run(s) did not pass
[INFO]   - full suite: exit 1, 1 failing test(s)
[INFO] GATE FAILED (exit 3): 1 test run(s) did not pass. A red suite is never reported as green.
```

That commit's script is tree-identical to the final script except for the 4-line `docker inspect`
try/catch added in this story's final commit (see "Files and commit").

### 2. Preflight at the final revision (current environment)

```text
cd C:\Projects\Mailer\services\mailer
powershell -NoProfile -ExecutionPolicy Bypass -Command '$env:PATH = "C:\Program Files\dotnet;" + $env:PATH; & C:\Projects\Mailer\services\mailer\scripts\sandbox-e2e.ps1 -LogPath ...'
```

Exit `1` (preflight), before restore/build/test:

```text
[INFO] dotnet: 11.0.101
[ERROR] Container mailer-test-postgres-shared is missing or unreadable (failed to connect to the docker API at npipe:////./pipe/docker_engine; ...). No container was created or started; provision the approved shared test service first.
[INFO] GATE FAILED (exit 1)
```

The hardened preflight was also exercised with `-Container does-not-exist`: same exit `1` with the
docker connection error, confirming the new try/catch reports the real cause and never starts a
container. This is the only unchecked acceptance item at HEAD: the full suite cannot be re-run
until the pre-provisioned container is restored by the operator. The 1112-test result above is
from the prior run at the tree-identical script revision, not fabricated.

### 3. Boundary/negative runs (fail-closed behavior)

```text
powershell -File .\\scripts\\sandbox-e2e.ps1 -ServicesRoot C:\Projects\Mailer\does-not-exist
  [ERROR] global.json not found at C:\Projects\Mailer\does-not-exist\global.json.
  [INFO] GATE FAILED (exit 1)

powershell -File .\\scripts\\sandbox-e2e.ps1 -Container does-not-exist
  [ERROR] Container does-not-exist is missing or unreadable (...). No container was created or started; ...
  [INFO] GATE FAILED (exit 1)
```

`git diff --check` on the whole work tree exits 0 with no whitespace errors; its only output is
the LF-to-CRLF conversion notice for the pre-existing `MASTER_ISSUES.csv` and `_EPIC_MANIFEST.md`
edits, which are outside this story and were not touched by it.

## Pre-existing full-suite failure (not caused by this story, not modified by it)

`Mailer.Tests.ArchitectureSchemaTests.Neutral_core_schema_snapshot_is_stable` fails because the
frozen `Mailer.Domain` type snapshot no longer matches the public types added after it froze.
`MLR-0092` (Done) froze the snapshot; later Done stories added Domain types without updating it:
`Mailer.Domain.Suppression.SuppressionRecord` from MLR-0085 (`91e1178`) is already whitelisted in
the test, but `Mailer.Domain.Dispatch.DeadLetter` from MLR-0103 (`b86925f`, Done) is not.
Expected `cc09d2eda58ea87a2e5a6450f9ef8176875da3cd2c7b9aeeb5f60380373f073d`, actual
`948fee18eed13f09d682ee70d87a34d273b6fc04b`. Earlier ledger evidence (review of
`0d0538e89e04671b70e49dadb46a3f95d7d13f4d`) records the same test failing before MLR-0103, so
it is stale at HEAD and belongs to the schema-ownership story, not to MLR-0102. It is reported
here rather than papered over, and the script's exit 3 is the intended fail-closed behavior.

## Observed contract and non-claims

Observed through actual passing tests: a durable local slice from SDK POST to a scoped status read
with the outbox completed only after the mock transport acknowledgement; a crash after submission
is Unknown and redelivery does not resend; lease recovery fences expired/live leases and never
requeues Accepted/Unknown; suppression denies before a lease or route is carried; and duplicate
idempotency returns the original id without a new reservation or a reopened dispatch.

Non-claims: no real SES, DNS, network, credentials, live API/worker, or real recipient was used;
no inbox or delivery claim (an accepted transport receipt is not inbox); durability is observed
only in the local PostgreSQL test database, which the fixture allocates and drops per run; the
pre-provisioned container is reused and this script never manages containers; and the full suite
is not green at HEAD for the pre-existing reason above.

## Files and commit

- Implementation commit `54be55e89488b894f0ffe9665f9082579264c0d` — `services/mailer/scripts/sandbox-e2e.ps1`, 529 lines (the full smoke command).
- This story's final commit adds the 4-line `docker inspect` try/catch to that script (missing
  container now prints the docker error and still exits 1) and this evidence file. `submit`
  records the final HEAD revision with native evidence. No other files changed by this story.
  Pre-existing unstaged edits to the two backlog files and the untracked
  `clients/typescript/dist`/`node_modules` were left untouched.
- `git diff --check` and the script's own hygiene gate both pass on the scoped files.

## Known gaps / untested

- Local fixture evidence only: no real SES, DNS, live Mailer API/worker, real delivery or durability.
- The full suite is red at HEAD for the pre-existing Domain snapshot failure described above; this
  story does not own that file or that story's fix. A full re-run at the final revision is blocked
  until the pre-provisioned `mailer-test-postgres-shared` container is restored (absent at
  2026-12-25T20:55Z; not created by this run per LOCAL_ENTRY policy).
- The smoke asserts outcomes from TRX results; there is no signing or external attestation.
- A from-scratch clone build was not run: creating a worktree or clone is outside the allowed
  operations for this checkout, so "fresh setup" is a restore plus a full non-incremental rebuild
  in the existing checkout.
- The empty-filter control exits 0 on this SDK because `dotnet test` treats an empty filter as a
  successful no-op; the script detects the zero-result TRX and treats that as fail-closed rather
  than a pass.
- The approved SDK must be first on PATH; the script itself does not relocate it.

## Parent coverage

The MLR-0102 step is satisfied by the repeatable command, its executed results and the explicit
record of the pre-existing red and the current container prerequisite. It does not by itself
satisfy any parent V3 criterion that requires green full-suite results at HEAD; that requires the
owner of the stale Domain snapshot to update it, after which the same command should exit 0 with
the container available.