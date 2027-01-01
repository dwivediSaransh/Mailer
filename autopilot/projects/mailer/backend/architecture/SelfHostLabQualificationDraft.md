# Self-Host Lab Qualification and Recovery Runbook Draft (MLR-0318)

| Field | Value |
|---|---|
| Story | `MLR-0318` - Draft the self-host lab qualification and recovery runbook |
| Gate | `MAILER_LOCAL_PARALLEL_BACKLOG` ([local-parallel-backlog.json](../../governance/decisions/local-parallel-backlog.json)) |
| Scope | `autopilot/projects/mailer/backend/architecture/SelfHostLabQualificationDraft.md` (only) |
| Hard dependencies | `MLR-0130` (`Done`, commit `77af39eb7c0b4bb4ad3eac3ad8bcbb34f16bf6dc`), `MLR-0111` (`Done`, commit `c323e8137024840f805c5ba6ef8c1e336c954889`) |
| Companion for | `MLR-0230` ([mlr-0230.md](../../agent-packages/gated/mlr-0230.md), held under `G4_SIGNOFF; SELFHOST_LAB`) |
| Baseline | `feature/mailer-core` |

This document defines the qualification guardrails, outage/monitoring thresholds, on-call responsibilities, and restore/reconcile drill mapping for a **future isolated self-host MTA lab**. It is a local preparation artifact for `MLR-0230` (`SelfHostReadinessPlan.md`) and does **not** authorize infrastructure provisioning, DNS writes, live email delivery, runtime worker registration, or external egress.

---

## 1. Boundaries and Non-Claims

1. **No infrastructure or live delivery:** No cloud VM/container, static IP, DNS/PTR record, external MTA service, or public listener is provisioned or exercised in `MAILER_LOCAL_PARALLEL_BACKLOG`.
2. **No runtime or deployment wiring:** `Program.cs`, `Mailer.Worker`, and release/deployment manifests remain untouched.
3. **No synthetic proof of external deliverability:** Loopback/in-memory tests (`RestoreReconciliationTests`, `RouteVersionSwitchTests`, `RoutePauseTests`, `ScriptedSmtpFixture`) verify domain/application/policy invariants only; they do not prove ISP inbox placement, PTR/DKIM acceptance, or PostgreSQL container execution when no DB service is provisioned.
4. **Assumptions vs. observations separated:** Section 2 and Section 3.1 list only facts directly observed in this repository. Section 3.2 and Sections 4–6 define target lab guardrails and scenario assumptions pending external verification (Section 3.3 and Section 7).

---

## 2. Traceability to Repository Inputs and Documented References

| Concept / Guardrail | Repository Input / Reference | Observed Role in Codebase / Docs |
|---|---|---|
| Restore state preservation & `Unknown` pinning | `services/mailer/tests/Mailer.Tests/RestoreReconciliationTests.cs`, `services/mailer/src/Mailer.Domain/Messages/OutboxItem.cs` (`MLR-0130`) | `OutboxItem.Restore` preserves archived `OutboxState` (`InProgress`, `Sent`, `Failed`, `Unknown`) without re-queuing to `Pending`; `OutboxStore.ClaimAsync` / `ClaimScopedAsync` (`Mailer.Persistence.PostgreSql/OutboxStore.cs`) atomically claims only `Pending`, due rows. |
| Ambiguous handoff & replay authorization | `services/mailer/src/Mailer.Ports/ITransportReconciler.cs`, `services/mailer/src/Mailer.Application/Dispatch/ReplayPolicy.cs` | `ITransportReconciler.ReconcileAsync` maps unresolved observations to `StillUnknown` / `QuarantineUnknown` (`ResendAuthorized == false`). `ReplayPolicy.Decide` requires non-empty `Reason` and `Authorization`, `ResendAuthorized == true`, open replay window, and resolved + reviewed status for `UnknownOutcome`. |
| Safe pause, drain, probe & failback | `autopilot/projects/mailer/backend/operations/RouteMigrationRunbook.md` (`MLR-0111`), `services/mailer/src/Mailer.Application/Routing/RoutePauseService.cs`, `RouteHealthService.cs` | `RoutePauseService.PauseRoute` records an in-memory audit event and blocks new unsent attempts without rerouting to another version or touching terminal/unknown attempts. `RouteHealthService.RecordOutcome` opens the circuit at consecutive-failure threshold and admits a single half-open probe after the recovery window. |
| Operator administrative surface | `services/mailer/src/Mailer.Api/Endpoints/OperatorEndpoints.cs` | Exposes `/v1/operator/tenants/{tenantId}/pause` and `/v1/operator/tenants/{tenantId}/dead-letters/{deadLetterId}/replay`; fails closed if `IOperatorPrincipalResolver` or `IOperatorReplayEligibility` is missing. |
| Local backup & restore safety gates | `services/mailer/scripts/local-backup.ps1`, `services/mailer/scripts/local-restore.ps1` (`MLR-0129`) | Fail-closed loopback-only `pg_dump` / `pg_restore` scripts requiring `-ConfirmNoSendDisposableDb` and `-ConfirmWorkersStopped`, refusing active worker processes and reconciling restored tables against the archive. |
| Transport boundary & protocol bounds | `autopilot/projects/mailer/docs/CORE_CONTRACT.md`, `autopilot/projects/mailer/backend/architecture/ProprietaryMtaProtocol.md` | Enforces single-recipient `TransportSubmission`, `RouteVersionId` immutability, pre-session `ExpiresAt` expiry check, `CommitPending` -> `Unknown` quarantine, and Section 7 open DNS/PTR/TLS/SSRF prerequisites. |
| Cost & operational input dependencies | `autopilot/projects/mailer/backend/architecture/SelfHostCostScenarioDraft.md` (`MLR-0312`) | Links `TransportUsageFact` / `TransportHealthRollup` (`MLR-0178`) and `TransportCostModel.md` (`MLR-0179`) to staffing, backup RPO/RTO, queue age, and IP/PTR/abuse metrics. |

---

## 3. Observed Inputs vs. Scenario Assumptions vs. Missing Evidence

### 3.1 Observed Repository Facts

- **Domain & Application Guards:** `OutboxItem.Restore`, `ReplayPolicy.Decide`, `RoutePauseService`, and `RouteHealthService` are implemented and covered by in-memory/unit fixtures (`RestoreReconciliationTests.cs`, `RouteVersionSwitchTests.cs`, `RoutePauseTests.cs`).
- **Known Runtime Caveat (`RoutePauseService`):** As documented in `RoutePauseService.cs` and `RouteMigrationRunbook.md`, the pause store and audit list are **in-memory** and lost on process restart; durable pause state across restarts requires persistence wiring in the host.
- **Known Test Environment Caveat (`RestoreClaimPersistenceTests`):** Real PostgreSQL atomic claim tests (`OutboxStore.ClaimAsync`) and `local-backup.ps1` / `local-restore.ps1` end-to-end runs require a provisioned PostgreSQL instance (`mailer-test-postgres-shared` or `MAILER_POSTGRES_TEST_CONNECTION`) and `pg_dump`/`pg_restore`; they are not executed when no DB listener is present.

### 3.2 Scenario Assumptions (Design Guardrails — Not Yet Measured)

- The future isolated lab (`SELFHOST_LAB`) is assumed to run on dedicated non-production compute with a dedicated non-production domain/subdomain, dedicated static IP(s), and an isolated PostgreSQL instance.
- Numeric thresholds in Section 4 (e.g., RPO/RTO targets, queue-age limits, consecutive-failure counts, and patching SLAs) are **proposed lab qualification targets** to be calibrated and signed off during `MLR-0230` and `G4_SIGNOFF`, not observed production measurements.

### 3.3 Missing External & Infrastructure Evidence

| Evidence Category | Missing Artifact / Measurement | Why Absent in Local Lane |
|---|---|---|
| **Network & Egress** | Verified firewall/egress ACLs proving fail-closed default deny on TCP `25`, `465`, `587` and SSRF/private-IP blocking on resolved MX records. | No cloud VPC, host firewall, or outbound internet egress exists locally. |
| **DNS / PTR / Auth** | Live `PTR` (rDNS) match to `EHLO` banner, `SPF`, `DKIM` selector DNS records, `DMARC` policy, and ISP Feedback Loop (FBL) enrollment. | Live DNS writes and provider/ISP registrations are prohibited locally. |
| **TLS & Certificates** | Validated TLS cert chain, MTA-STS policy / DANE TLSA alignment (if used), and cipher-suite negotiation against external MXs. | Loopback `ScriptedSmtpFixture` does not exercise external MX TLS negotiation. |
| **PostgreSQL & Spool DR** | Measured RPO/RTO timings from `pg_dump`/`pg_restore` + MTA spool snapshot + DKIM key escrow restore under load. | No live PostgreSQL container or MTA spool host is provisioned here. |
| **On-Call & Alerting** | Configured alert routing, synthetic pager/escalation drill, and measured triage/remediation time for `Unknown` quarantine and blocklist events. | No monitoring stack, pager rotation, or live ops team is active in local scope. |

---

## 4. Isolated Lab Guardrails

### 4.1 Fail-Closed Egress & Open-Relay Prevention

1. **Default-Deny Outbound SMTP:** Host and VPC egress rules must deny TCP `25`, `465`, and `587` by default. Only explicitly allowlisted lab sink IPs or designated test-mailbox domains may be reachable during lab qualification.
2. **SSRF & Private-IP Filtering:** Before opening an outbound SMTP socket, any MX-resolved target IP must be checked against loopback (`127.0.0.0/8`, `::1`), link-local/metadata (`169.254.0.0/16`, `fe80::/10`), and RFC 1918/4193 private ranges, failing closed (`PolicyBlocked`) on match unless explicitly running in local loopback fixture mode.
3. **No Open Relay:** The lab MTA must reject unauthenticated external submission and relay attempts (`550`/`554`), accept work solely from the authenticated `Mailer.Worker` boundary, and enforce single-recipient `TransportSubmission` (`ProprietaryMtaProtocol.md` Section 5.2).
4. **Recipient Domain Guard:** Lab builds must enforce `.invalid` or an explicit allowlisted lab test-domain list; real customer/external domains must be rejected before session start.

### 4.2 PTR, TLS, SPF, DKIM, and DMARC Prerequisites

1. **Forward/Reverse DNS (`PTR`):** Every dedicated lab egress IP must have a forward `A`/`AAAA` record matching its `EHLO` hostname and a matching `PTR` record verified prior to any external MX probe.
2. **SPF & DMARC:** Lab sending domain must publish a scoped `SPF` (`v=spf1`) authorizing only the lab egress IP(s) and a `DMARC` record with `rua`/`ruf` directed to a controlled lab sink.
3. **DKIM Key Management:** Private DKIM signing keys must be generated in an isolated secret store/HSM/escrow, never committed to Git, backed up encrypted separately from the database, and rotated on a documented cadence (e.g., 90 days) with overlapping selector publication.
4. **TLS Policy:** Outbound MTA must require TLS (`STARTTLS`) with minimum TLS 1.2+, verified certificate validation policy (opportunistic vs. strict MTA-STS/DANE documented per lab test), and bounded handshake timeouts.

### 4.3 Patching Cadence & Safe Drain

1. **Scheduled & Emergency Patching:** OS security updates, `.NET` runtime patches, and MTA engine updates follow a defined cadence (e.g., monthly scheduled window; <= 24h for critical CVEs).
2. **Pause-Before-Patch:** Before taking a lab MTA host offline, operators must pause the corresponding `RouteVersionId` via `RoutePauseService.PauseRoute` (or `POST /v1/operator/tenants/{tenantId}/pause`), allow in-flight `CommitPending` attempts to reach a terminal or `Unknown` state, and verify zero active worker claims before stopping the service.
3. **Rollback:** Keep previous immutable container/package image and route version available so failed patches roll back by draining and re-pinning future unsent work (`RouteMigrationRunbook.md`).

### 4.4 Backup & Key Escrow

1. **Scope of Backup:** Every backup cycle must capture: (a) PostgreSQL state (`messages`, `recipients`, `outbox`, `send_attempts`, `idempotency`, `suppression`, `dead_letters`, `event_ledger`), (b) MTA disk spool (if any local spool exists), and (c) encrypted DKIM private keys and route configuration metadata.
2. **Fail-Closed Restore Rules:** Modeled on `local-backup.ps1` and `local-restore.ps1`:
   - Require explicit confirmation that workers are stopped (`-ConfirmWorkersStopped`) and target is isolated/no-send (`-ConfirmNoSendDisposableDb`) before restoring.
   - Refuse restore if any worker process is active or if target host/database matches production patterns.
   - Reconcile restored table inventory and row counts against archive manifest before any worker starts.
3. **Proposed Lab Targets (Assumed):** RPO <= 15 minutes (DB WAL/snapshot) and RTO <= 60 minutes for isolated lab recovery; must be measured in an actual lab drill before `MLR-0230` sign-off.

### 4.5 Outage Thresholds & Monitoring

| Signal | Source Interface / Metric | Proposed Lab Threshold (Assumed) | Automated / Operator Action |
|---|---|---|---|
| **Consecutive Transport Failures** | `RouteHealthService.RecordOutcome` (`RouteHealthOptions`) | `>= 5` consecutive failures (or configured lab threshold) | Circuit opens automatically; blocks new claims for recovery window, then admits 1 half-open probe. |
| **Ambiguous Handoff (`Unknown`) Spike** | `TransportUsageFact.UnknownOutcomeCount` / `DeadLetterReasonCode.UnknownOutcome` | `>= 3` unresolved `Unknown` outcomes in 5 min or `> 1%` of window | Page on-call; pause affected `RouteVersionId` via `RoutePauseService`; **never** auto-retry or failover. |
| **Queue Age / Expiry Breach** | `ExpiresAt` expirations (`PolicyBlocked`), `DelayCount` | p95 queue age `> 10 min` or expiry rate `> 2%` over 15 min | Investigate MX throttling/deferrals; pause route if downstream MX is tarpitting. |
| **Bounce / Complaint Spike** | `TransportUsageFact.ComplaintRate`, `BounceCount` | `ComplaintRate >= 0.1%` or hard bounce spike `> 2%` | Immediate `RoutePauseService.PauseRoute`; inspect FBL/tenant stream; block abusive sender/tenant. |
| **Host / Spool / TLS Health** | Disk usage, TLS handshake error rate, PTR/DNS drift check | Spool disk `>= 80%` or PTR/DKIM check failure | Fail-closed route pause; block new intake/dispatch until resolved. |

### 4.6 On-Call Responsibilities

1. **Primary On-Call:** Monitors alerts, executes `RoutePauseService` / `OperatorEndpoints` pauses on reputation or `Unknown` spikes, triages `DeadLetterRecord` entries, and executes `local-backup.ps1` / `local-restore.ps1` (or lab equivalents) during persistence incidents.
2. **Escalation / Deliverability Owner:** Handles ISP FBL complaints, blocklist delisting, DNS/PTR/DKIM rotation incidents, and authorizes `ReplayRequest` tickets only after root cause and external MX state are verified.
3. **Strict Prohibition:** On-call operators must **never** manually update `OutboxState` rows to `Pending` in PostgreSQL or bypass `ITransportReconciler` / `ReplayPolicy.Decide` to force-resend `Unknown` attempts.

---

## 5. Restore and Reconcile Drill Mapped to Existing Mailer Interfaces

This drill validates that recovering Mailer persistence after a simulated host/database failure **never** causes duplicate sends or silent failovers.

| Drill Phase | Concrete Action | Mapped Mailer Interface / Script | Expected Fail-Closed Invariant |
|---|---|---|---|
| **1. Pre-Drill Freeze & Backup** | Pause active route and capture consistent DB snapshot while workers are running or cleanly drained. | `RoutePauseService.PauseRoute(...)` / `POST /v1/operator/tenants/{tenantId}/pause`; `services/mailer/scripts/local-backup.ps1` | Pause audit event recorded; `pg_dump` custom archive + SHA-256 + RPO timing JSON written without stopping workers (`local-backup.ps1`). |
| **2. Simulated Failure & Worker Stop** | Stop all `Mailer.Worker` processes (simulating crash mid-dispatch with `InProgress`, `Sent`, `Failed`, `Unknown`, and `Pending` rows). | Host/process stop (`-ConfirmWorkersStopped` precondition) | No worker holds an active lease; `CommitPending` crashes remain `Unknown` / `InProgress` in archived state. |
| **3. Isolated Restore** | Restore archive into an isolated, no-send target DB with workers stopped. | `services/mailer/scripts/local-restore.ps1 -ConfirmNoSendDisposableDb -ConfirmWorkersStopped` | Script refuses active workers or non-isolated targets; restores schema/data and verifies every archive table exists in target. |
| **4. Rehydration & Claim Gate** | Rehydrate outbox rows and attempt worker claim on restored DB. | `OutboxItem.Restore(...)` (`Mailer.Domain/Messages/OutboxItem.cs`); `OutboxStore.ClaimAsync(...)` (`Mailer.Persistence.PostgreSql/OutboxStore.cs`) | `InProgress`, `Sent`, `Failed`, and `Unknown` rows retain their archived `OutboxState` and are **never** re-queued to `Pending`; `ClaimAsync` claims only `Pending`, due rows. |
| **5. Ambiguous Attempt Reconciliation** | Query external/sink evidence for any `Unknown` attempt before any replay. | `ITransportReconciler.ReconcileAsync(ReconciliationQuery, CancellationToken)` (`Mailer.Ports/ITransportReconciler.cs`) | Unresolved observations return `ReconciliationStatus.StillUnknown` + `QuarantineUnknown` (`ResendAuthorized == false`). Only proven pre-acceptance failure sets `ResendAuthorized == true`. |
| **6. Operator Replay & Resume** | Evaluate replay eligibility for dead-lettered items, then resume route with single-probe verification. | `ReplayPolicy.Decide(DeadLetterRecord, ReplayRequest, now)`; `POST /v1/operator/tenants/{tenantId}/dead-letters/{deadLetterId}/replay`; `RouteHealthService.RecordOutcome(...)`; `RoutePauseService` resume | `ReplayPolicy.Decide` blocks unresolved or unreviewed `UnknownOutcome` records. After resume, `RouteHealthService` admits at most one half-open probe before closing circuit. |

---

## 6. Prerequisites for Actual Infrastructure and On-Call Verification (`MLR-0230`)

Before `MLR-0230` (`SelfHostReadinessPlan.md`) or any `SELFHOST_LAB` provisioning can be approved:

1. **Governance Approvals:** Explicit human sign-off on `G4_SIGNOFF` and `SELFHOST_LAB` (plus `G6_DECISION`, `PROPRIETARY_FEASIBILITY`, `G7A_SIGNOFF`, and `EXTERNAL_ACTIVATION` before any non-loopback MTA registration).
2. **Provisioned Lab Infrastructure:** Isolated non-production host/subnet with verified default-deny egress ACLs, dedicated static IP(s), verified `PTR`/`EHLO`/SPF/DKIM/DMARC records, and provisioned PostgreSQL test/lab instance.
3. **Executed End-to-End Drills:**
   - Successful execution of `RestoreClaimPersistenceTests` against a live PostgreSQL instance (`OutboxStore.ClaimAsync` atomic claim proof).
   - Timed execution of `local-backup.ps1` and `local-restore.ps1` (or lab DR equivalent) recording actual RPO/RTO and table reconciliation logs.
   - Executed on-call tabletop/pager drill verifying pause, `Unknown` quarantine triage, and single-probe recovery.

---

## 7. Verification & Evidence Record

- **Scope:** Only `autopilot/projects/mailer/backend/architecture/SelfHostLabQualificationDraft.md` (this file). No runtime code, `Program.cs`, deployment config, or ledger files modified.
- **Local Verification Commands Executed:**
  - `dotnet --list-sdks` (`.NET SDK 11.0.101` verified).
  - `dotnet test tests/Mailer.Tests/Mailer.Tests.csproj --nologo --filter "FullyQualifiedName~RestoreReconciliationTests|FullyQualifiedName~RouteVersionSwitchTests|FullyQualifiedName~RoutePauseTests" --verbosity minimal` (from `services/mailer` — verifies the underlying domain/application invariants cited in Section 2 and Section 5).
  - `git diff --check` (no whitespace/conflict-marker errors).
  - Redacted staged secret scan (`gitleaks protect --staged --redact`).
- **Untested / Pending Conditions:**
  - `RestoreClaimPersistenceTests` (PostgreSQL `OutboxStore.ClaimAsync`), `local-backup.ps1`, and `local-restore.ps1` were not executed because no PostgreSQL container/service is provisioned in this local lane.
  - No live SMTP, DNS/PTR/DKIM/TLS, firewall egress, or on-call pager drill was executed (`MAILER_LOCAL_PARALLEL_BACKLOG` local-only boundary).
