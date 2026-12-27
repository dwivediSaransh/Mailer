# Local Failure Rehearsal (Game Day) — MLR-0136

Parent V3: 07.08 (2/2). Story: MLR-0136. Priority: P0. Wave: W2. Target role: A06.
Gate: `LOCAL_ENTRY` — local fake/mock only. This file is an evidence/verification artifact: it changes no service code and does not edit the ledger, views, claims, or receipts (the shared Python workflow owns those).

| Field | Value |
| --- | --- |
| Story | MLR-0136 — Perform local failure rehearsal |
| Baseline | `feature/mailer-core`, HEAD `fc2b43f` (`MLR-0135 add incident and rollback runbook`) |
| Hard dependency | MLR-0135 (`Done`, commit `fc2b43f81f1f0b9d8dd4c6bb5c0f63cceebd67c0`, `autopilot/projects/mailer/backend/operations/IncidentRunbook.md`) |
| Referenced contracts & inputs | `autopilot/projects/mailer/docs/CORE_CONTRACT.md`, `autopilot/projects/mailer/docs/EXTERNAL_ROOT_EXECUTION.md`, `services/mailer/infra/monitoring/mailer-alerts.json`, `services/mailer/scripts/assert-local-safety.ps1`, `services/mailer/scripts/local-restore.ps1` |
| Environment | Windows PowerShell 5.1, .NET SDK `11.0.101` (`global.json`), projects targeting `net10.0` |

## 1. Baseline build and local containment gate

1. **Toolchain & solution build**:
   - Command: `dotnet --list-sdks`
   - Output: `11.0.101 [C:\Program Files\Microsoft Visual Studio\18\Community\VC\Tools\MSVC\...]` -> exit `0` (`11.0.101 [C:\Program Files\dotnet\sdk]`).
   - Command: `cd C:/Projects/Mailer/services/mailer ; dotnet build Mailer.sln --nologo -v minimal`
   - Output: `Build succeeded.` (`12 Warning(s)` for `CS1668` missing VC++ `LIB` path, `0 Error(s)`), exit `0`.
2. **Local fixture containment gate (`assert-local-safety.ps1`)**:
   - Command: `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\assert-local-safety.ps1 -SkipBuild -LogPath C:\Users\DELL\.gemini\antigravity\brain\9b74c065-4569-4449-a239-b55d13b21a25\scratch\mlr0136-safety.log`
   - Output: exit `0`, `GATE PASSED: static configuration, private ports, negative/positive fixture smoke and log containment checks succeeded.`
   - Observed checks:
     - `1/5 static configuration`: `PASS static configuration checked (3 appsettings files)`
     - `2/5 private ports`: `PASS compose.yaml has 4 published port mappings, all bound to 127.0.0.1`
     - `3/5 negative and positive fixture smoke`:
       - `negative-api-public-smtp`: refused `smtp.example.com` before listening (`EXIT: -532462766 HEALTHY: False`)
       - `negative-worker-ses-credentials`: refused configured SES credentials (`EXIT: 2 HEALTHY: False`)
       - `negative-worker-non-synthetic-recipient`: refused `ceo@ceo` (`EXIT: 2 HEALTHY: False`)
       - `positive-api-safe`: answered `GET http://127.0.0.1:49869/health` with `200` (`HEALTHY: True`)
     - `4/5 log containment scan`: `PASS log scan: no real mail domains, AWS key IDs, private key blocks or credential assignments in fixture output`
     - `5/5 network containment record`: `docker compose ... ps` exited `1` (Docker daemon pipe not running; live listener observation skipped, containment rests on `compose.yaml` `127.0.0.1` bindings).

## 2. Rehearsal pillar 1 — Synthetic queue / worker fault

- **Command (in-memory queue & worker fault suite)**:
  ```powershell
  cd C:/Projects/Mailer/services/mailer
  dotnet test tests/Mailer.Tests/Mailer.Tests.csproj --no-build --nologo --filter "FullyQualifiedName~LocalQueueTests|FullyQualifiedName~DispatchWorkerTests"
  ```
- **Result**: exit `0` — `Passed!  - Failed:     0, Passed:    18, Skipped:     0, Total:    18, Duration: 146 ms - Mailer.Tests.dll (net10.0)`.
- **Decision / invariant verified**: `LocalQueueTests` and `DispatchWorkerTests` exercise synthetic queue delivery, worker dispatch fault handling, and bounded local queue behavior without network calls or live providers.
- **PostgreSQL-backed queue/lease fault suites (untested in this environment)**:
  - Command:
    ```powershell
    dotnet test tests/Mailer.Tests/Mailer.Tests.csproj --no-build --nologo --filter "FullyQualifiedName~LocalQueueTests|FullyQualifiedName~DispatchWorkerTests|FullyQualifiedName~LeaseRecoveryTests|FullyQualifiedName~OutboxRelayTests|FullyQualifiedName~DeadLetterStoreTests"
    ```
  - Result: exit `1` — `Failed:    32, Passed:    18, Skipped:     0, Total:    50, Duration: 1 s`.
  - All 32 failures (`LeaseRecoveryTests`, `OutboxRelayTests`, `DeadLetterStoreTests`) failed in fixture setup with:
    `System.InvalidOperationException : Mailer tests require the pre-provisioned mailer-test-postgres-shared service or an explicit disposable connection. Automatic container or database-server creation is disabled.`

## 3. Rehearsal pillar 2 — Administrative pause & admission gate

- **Command**:
  ```powershell
  cd C:/Projects/Mailer/services/mailer
  dotnet test tests/Mailer.Tests/Mailer.Tests.csproj --no-build --nologo --filter "FullyQualifiedName~RoutePauseTests|FullyQualifiedName~OperatorCommandTests|FullyQualifiedName~OperatorEndpointTests|FullyQualifiedName~DispatchAdmissionTests"
  ```
- **Result**: exit `0` — `Passed!  - Failed:     0, Passed:    64, Skipped:     0, Total:    64, Duration: 1 s - Mailer.Tests.dll (net10.0)`.
- **Decision / invariant verified**:
  - `RoutePauseTests`: circuit breaker opens at failure threshold, refuses during recovery window, manual pause gate refuses pinned route while paused, audits pause/resume with operator, reason, scope, and timestamp, and never substitutes an alternate route.
  - `OperatorCommandTests` & `OperatorEndpointTests`: authorized RBAC operator pause/replay commands and endpoints audit and enforce scope boundaries.
  - `DispatchAdmissionTests`: final dispatch admission enforces pause, suppression, and expiry before any transport call (`CORE_CONTRACT.md`).

## 4. Rehearsal pillar 3 — Restore reconciliation & fail-closed restore safety

- **Command (domain/reconciliation guard)**:
  ```powershell
  cd C:/Projects/Mailer/services/mailer
  dotnet test tests/Mailer.Tests/Mailer.Tests.csproj --no-build --nologo --filter "FullyQualifiedName~RestoreReconciliationTests"
  ```
  (Included in the combined 46-test run below: `RestoreReconciliationTests` passed all domain/reconciliation assertions; `OutboxItem.Restore` preserves archived states and never converts `InProgress`/`Sent`/`Failed`/`Unknown` to `Pending`, and restored `Unknown` attempts stay pinned until explicit resolution and review.)
- **Command (fail-closed restore script safety refusal)**:
  ```powershell
  cd C:/Projects/Mailer/services/mailer
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\local-restore.ps1 -BackupFile C:\nonexistent.dump -ConnectionString "Host=127.0.0.1;Port=55432;Database=mlr0136_dst;Username=postgres" -LogPath C:\Users\DELL\.gemini\antigravity\brain\9b74c065-4569-4449-a239-b55d13b21a25\scratch\mlr0136-restore-refusal.log
  ```
- **Result**: exit `3` (`ERROR: Restore requires -ConfirmNoSendDisposableDb: the target must be an isolated no-send disposable database.`), confirming fail-closed safety refusal when required confirmations are omitted.

## 5. Rehearsal pillar 4 — Replay guard

- **Command**:
  ```powershell
  cd C:/Projects/Mailer/services/mailer
  dotnet test tests/Mailer.Tests/Mailer.Tests.csproj --no-build --nologo --filter "FullyQualifiedName~RestoreReconciliationTests|FullyQualifiedName~ReplayPolicyTests|FullyQualifiedName~DispatchRaceTests|FullyQualifiedName~TelemetryTests"
  ```
- **Result**: exit `0` — `Passed!  - Failed:     0, Passed:    46, Skipped:     0, Total:    46, Duration: 125 ms - Mailer.Tests.dll (net10.0)`.
- **Decision / invariant verified**:
  - `ReplayPolicyTests`: authorizes replay only with explicit authorization, reason, proven preacceptance `TransientPreacceptanceFailure`, and request timestamp strictly before expiry; blocks permanent, policy-blocked, unmatched, `Unknown`, missing-expiry, and expired requests.
  - `DispatchRaceTests`: concurrent dispatch race protection preserves single-winner lease/fencing invariants.
- **PostgreSQL-backed outcome persistence (`AttemptOutcomeTests`, untested in this environment)**:
  - Running `AttemptOutcomeTests` failed 10/10 in `AttemptLeaseFixture.InitializeAsync()` with the same `mailer-test-postgres-shared` precondition error (no pre-provisioned PostgreSQL service running).

## 6. Rehearsal pillar 5 — Synthetic alert evaluation & redacted telemetry

- **Telemetry unit tests**: `TelemetryTests` passed inside the 46-test run above (exit `0`).
- **Synthetic alert rule evaluation (`services/mailer/infra/monitoring/mailer-alerts.json`)**:
  - Command:
    ```powershell
    python -c "import json; d=json.load(open('C:/Projects/Mailer/services/mailer/infra/monitoring/mailer-alerts.json')); forbidden=set(d['redactionPolicy']['forbiddenFields']); ops={'>': lambda a,b: a>b, '>=': lambda a,b: a>=b}; [print(a['id'], a['severity'], a['ownerRole'], 'trigger_ok' if (ops[a['condition']['operator']]((a['syntheticTriggerInput'][a['condition']['numerator']]/a['syntheticTriggerInput'][a['condition']['denominator']]) if a['condition']['aggregation']=='ratio' else a['syntheticTriggerInput'][a['condition']['value']], a['condition']['threshold']) and all(ops[r['operator']](a['syntheticTriggerInput'][k], r['threshold']) for k,r in a['condition'].get('requires',{}).items())) else 'FAIL', 'neg_ok' if not (ops[a['condition']['operator']]((a['negativeCase'][a['condition']['numerator']]/a['negativeCase'][a['condition']['denominator']]) if a['condition']['aggregation']=='ratio' else a['negativeCase'][a['condition']['value']], a['condition']['threshold']) and all(ops[r['operator']](a['negativeCase'][k], r['threshold']) for k,r in a['condition'].get('requires',{}).items())) else 'FAIL', 'redaction_ok' if not (forbidden & set(a['syntheticTriggerInput'])) else 'FAIL') for a in d['alerts']]"
    ```
  - Output (exit `0`):
    - `MLR-ALERT-QUEUE-AGE sev2 backend-oncall trigger_ok neg_ok redaction_ok`
    - `MLR-ALERT-UNKNOWN-OUTCOME sev1 backend-oncall trigger_ok neg_ok redaction_ok`
    - `MLR-ALERT-FAILURE-SPIKE sev2 backend-oncall trigger_ok neg_ok redaction_ok`
    - `MLR-ALERT-STALE-EVENTS sev2 platform-ops trigger_ok neg_ok redaction_ok`
- **No Sev-1/2 waiver**: Verified per `IncidentRunbook.md` §1 — `MLR-ALERT-UNKNOWN-OUTCOME` is `sev1` (`backend-oncall`) and triggers quarantine without blind resend.

## 7. Known gaps / untested conditions

- **No cloud or live provider evidence**: No real SES, DNS writes, live Mailer API/worker deployment, real recipients, or controlled sends were executed (`LOCAL_ENTRY` gate).
- **PostgreSQL-backed tests not executed**: `LeaseRecoveryTests`, `OutboxRelayTests`, `DeadLetterStoreTests`, and `AttemptOutcomeTests` (42 tests total across the two filtered runs) failed fixture initialization because neither Docker (`//./pipe/docker_engine`) nor a pre-provisioned `mailer-test-postgres-shared` database was running in this environment.
- **Full `pg_dump` / `pg_restore` round-trip not executed**: `local-restore.ps1` was verified for fail-closed safety refusal (exit `3` without `-ConfirmNoSendDisposableDb`); a live restore against a running PostgreSQL instance was not executed.
- **Host OS**: Verified on Windows PowerShell 5.1 with .NET SDK `11.0.101`; Linux/macOS shells and other .NET SDK versions are untested.
