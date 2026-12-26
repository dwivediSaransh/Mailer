# Mailer Incident and Rollback Runbook (MLR-0135)

Parent V3: 07.08 (2/2). Story: MLR-0135. Priority: P0. Wave: W2. Target role: A06.
Gate: `LOCAL_ENTRY` — local fake/mock only. This file is a runbook/verification artifact: it
changes no service code and does not edit the ledger, views, claims or receipts (the shared
Python workflow owns those).

| Field | Value |
| --- | --- |
| Story | MLR-0135 — Write incident and rollback runbooks |
| Baseline | `feature/mailer-core`, commit `168e560` (MLR-0132) |
| Hard dependencies | MLR-0128 (Done), MLR-0130 (Done) |
| Referenced predecessor artifacts | `operations/TelemetryRunbook.md`, `operations/LocalContainment.md`, `services/mailer/tests/Mailer.Tests/RestoreReconciliationTests.cs`, `services/mailer/scripts/local-backup.ps1`, `services/mailer/scripts/local-restore.ps1`, `services/mailer/scripts/assert-local-safety.ps1` |
| Contract | `autopilot/projects/mailer/docs/CORE_CONTRACT.md` |

## 1. Severity policy and no-waiver rule

- **Sev-1 / Sev-2 waiver is not available.** A release, a pause lift, a replay, or a production
  promotion is blocked while any Sev-1 or Sev-2 condition is open. "It probably recovered" is
  not a disposition.
- Sev-1: suspected cross-tenant scope leak, suppression bypass, a `Unknown` handoff that cannot be
  fenced, or loss of the durable queue/DB (pre-commit `503` with no recovery path).
- Sev-2: sustained queue age, failure-spike ratio, stale trusted feedback, or DLQ growth without
  a cause identified.
- Lower severities are local hygiene: metric gaps, alert-rule gaps, documentation drift. They are
  tracked, not blockers.

## 2. Alert ownership and first response

Owners and thresholds are fixed by MLR-0128 (`services/mailer/infra/monitoring/mailer-alerts.json`,
documented in `operations/TelemetryRunbook.md`). The runbook adds the response procedure; it does
not invent thresholds.

| Alert | Severity | Owner | First response in an incident |
| --- | --- | --- | --- |
| `MLR-ALERT-QUEUE-AGE` (p95 `mailer.queue.age_seconds` > 300 for 5m) | sev2 | `backend-oncall` | Confirm outbox relay/worker lease health and queue depth before treating it as backlog; check whether a pause or circuit-open is expected. |
| `MLR-ALERT-UNKNOWN-OUTCOME` (>= 1 `mailer.dispatch.unknown_total` in 5m) | sev1 | `backend-oncall` | Quarantine the attempt, preserve its fenced lease, do **not** blind-resend or fail over; trace the provider accept/reject boundary. Escalate to the service owner. |
| `MLR-ALERT-FAILURE-SPIKE` (`not_accepted_permanent_count`/`attempt_count` > 0.05 over 10m) | sev2 | `backend-oncall` | Check suppression, route and sender authorization state; confirm a permanent rejection pattern before any retry. |
| `MLR-ALERT-STALE-EVENTS` (`mailer.feedback.last_event_age_seconds` > 900 for 5m, only when `accepted_count` > 0) | sev2 | `platform-ops` | Check feedback consumer and scoped ledger lag; a stale window with no accepted sends is not an alert. |

Rule: an alert with an owner role is an assignment, not a page. Routing beyond that role is an
operational decision owned by the service owner and is outside this story.

## 3. Stop / escalate / contain

Sequence when a Sev-1 condition appears or an alert is unowned:

1. **Stop future admission.** Raise the administrative pause at the narrowest boundary that
   covers the affected tenant/stream/global scope (MLR-0131 pause command and MLR-0132 pause
   endpoint). The pause stops new admission; it does **not** recall a handoff already accepted by
   a transport (`CORE_CONTRACT.md`).
2. **Freeze remediation changes.** No schema change, no manual row edits in live state, no replay
   until the incident owner has recorded the timeline and evidence.
3. **Escalate.** `backend-oncall` → service owner → local infrastructure owner. Escalate
   immediately on: unbounded `Unknown` quarantine growth, lease-fencing mismatch, pre-commit
   `503`/DB unavailability, or any suspected suppression bypass or scope leak.
4. **Capture evidence before acting.** Current alert evaluation, queue/outbox counts, `Unknown`
   and DLQ counts, the exact pause/resume audit records, and the request/attempt identifiers
   involved. Redact to the same bound as telemetry: no body, subject, recipient address, sender
   address or OTP.
5. **Communicate.** Status and next-update time to the service owner and the parent V3 owner; do
   not describe synthetic/local evidence as provider or production evidence.

## 4. Queue and recovery

Recovery order is fixed: observe → isolate → reconcile → replay only what is provable → re-arm.

1. **Observe.** Read DLQ (`mailer_dlq` / `DeadLetterStore`) and the `Unknown` quarantine first.
   A quarantined `Unknown` is neither a failure nor a retry candidate: a timeout or crash after a
   possible handoff is `Unknown` by definition, and the provider, not the Mailer, is the party
   that accepted responsibility.
2. **Isolate.** Keep the pause in place. Confirm workers are stopped or fenced before any restore
   or manual state change, so no writer races the repair. Use the same local containment basis as
   MLR-0028 (`assert-local-safety.ps1`): loopback-only fixture ports, synthetic recipients only.
3. **Reconcile.** Apply the MLR-0130 restore reconciliation rules to any restored or rehydrated
   state:
   - restored outbox rows keep their archived state and are never converted to `Pending`
     (`OutboxItem.Restore` preserves state; only a genuinely `Pending` row can be claimed);
   - restored `Unknown` attempts stay pinned until an explicit resolution **and** review — no
     replay, no blind resend;
   - only a proven preacceptance `NotAcceptedTransient` outcome under caps and expiry may be
     replayed (`ReplayPolicy`, `RetryPolicy`).
4. **Verify integrity before replay.** Suppression ledger facts and idempotency records are
   preserved and never deleted during recovery; replay dedupe relies on them. A suppression fact
   blocks future sends, it is not erased by an incident.
5. **Replay under caps.** Replay only proven preacceptance non-acceptances, bounded, with expiry
   and audit, and only after the pause is understood. Never replay `Unknown`, never replay an
   accepted/remote-accepted attempt as if it failed, and never widen scope to "retry everything".
6. **Re-arm in order.** Queue depth and alert state back to expected → pause lifted at the same
   boundary → worker health confirmed → Sev-1/2 conditions closed or explicitly waived by the
   service owner (a waiver is a recorded decision, not a silent skip). If a Sev-1/2 remains open,
   the incident stays open and the affected scope stays stopped.

## 5. Database rollback and forward-safe approach

Schema is versioned SQL under `src/Mailer.Persistence.PostgreSql/Migrations/` (`001_tenancy.sql` …
`009_dlq.sql`, with `007_outbox_claim_fence.sql` following `007_events.sql`).

- **Default: forward-safe additive migration.** Prefer the next numbered forward script over a
  destructive down-migration. Additive changes keep old rows readable and avoid deleting
  suppression, idempotency, DLQ or attempt facts.
- **Only `001_tenancy_down.sql` has a paired down script.** `002`–`009` are forward-only. A
  rollback for those is a restore, not a down-script, and must be treated as data loss for
  anything written after the backup.
- **Restore path (MLR-0129).** `local-backup.ps1` writes a custom-format `pg_dump` artifact plus a
  JSON timing record (RPO/RTO). `local-restore.ps1` requires explicit
  `-ConfirmNoSendDisposableDb` and `-ConfirmWorkersStopped`, refuses non-loopback or
  production-like targets, refuses `postgres`/`template0`/`template1`, refuses a non-empty target
  unless `-Force`, refuses while a Mailer worker is running, and reconciles the restored table set
  against the archive. Exit codes: `0` success, `2` precondition/tooling, `3` safety refusal,
  `4` tool failure.
- **Rollback procedure.** (1) Stop/pause writers and workers. (2) Restore into an isolated,
  disposable, no-send target with the MLR-0129 confirmations. (3) Run the MLR-0130 reconciliation
  checks before reconnecting any writer. (4) Compare the recovered row set against expectations
  and record the gap. (5) Only then repoint or reconnect, at the narrowest scope. (6) Re-run the
  focused restore/reconciliation tests and the containment gate before lifting the pause.
- **Never** delete suppression ledger facts, idempotency records, or DLQ/attempt history during
  recovery. Dropping them converts a recoverable incident into an unrecoverable one and can
  duplicate or bypass sends.
- Untested conditions: real SES, DNS writes, production-like target hosts, and any live writer
  behavior are outside this baseline. The down-script existence for `001` was checked by listing
  the migrations directory; it was not executed.

## 6. Verification of this artifact

```sh
git diff --check
```

Run from the repository root after staging the scoped file; exit `0` with no whitespace errors is
required. Then re-read this file against the criterion above and against the predecessor artifacts
named in the table, recording the exact commands and results in the submission evidence.

Focused checks that must be true of the content, not of a build:

- Names an alert owner per rule and a stop/escalate sequence that precedes replay.
- Describes queue recovery (DLQ/`Unknown` quarantine, preservation of suppression/idempotency,
  capped bounded replay of proven preacceptance transients only).
- Describes migration rollback/forward-safe behavior, including that only `001` has a down script
  and that restore requires workers stopped and a disposable no-send target.
- States the no-Sev-1/2 waiver rule and the local-only boundary.

Negative checks: any text recommending blind retry of `Unknown`, skipping restore reconciliation,
or waiving an open Sev-1/2 is rejected as a defect in this document.

## 7. Known gaps / untested

- Local fixture evidence only: no real SES, DNS write, live Mailer API/worker, real recipient, or
  controlled send; no Docker container operation was performed for this story.
- Alert evaluation was not re-run here; the alert names, severities and thresholds are taken from
  the accepted MLR-0128 artifact rather than re-derived.
- The `001` down script was listed but not executed; restore/reconciliation was not re-executed.
- Tested on Windows with the installed .NET SDK 11.0.101 and Git; other shells/OS/.NET versions
  are untested.