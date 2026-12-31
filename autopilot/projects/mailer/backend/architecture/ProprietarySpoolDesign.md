# Fixture-Only Proprietary Durable Spool Design (Local Specification)

- **Status:** Proposed (local design specification)
- **Date:** 2026-12-31
- **Story:** `MLR-0238`
- **Gate:** `MAILER_LOCAL_PARALLEL_BACKLOG` ([local-parallel-backlog.json](../../governance/decisions/local-parallel-backlog.json))
- **Predecessor Receipts (Done):**
  - `MLR-0237` (`10890731f009fa5ca7d08f54c4af47044e4a9b75`) — isolated SMTP state-machine prototype (`PrivateSmtpSession.cs`, `MtaProtocolTests.cs`, 10/10 passed on `.NET SDK 11.0.101`, `Mailer.sln` build 0 warnings/0 errors)
  - `MLR-0236` (`ProprietaryMtaProtocol.md`) — fixture-only proprietary SMTP session contract
  - `MLR-0100` (`49c76d1741acf3da76252a94ba4cfdb80b60b65c`) — normalized feedback and migration conformance (`MimeComposer` `Message-ID` preservation, `Unknown` quarantine, route pinning, late-fact immutability)
  - `MLR-0064` (`89cfcc48d2a8a9a0c22484864ebbf1daa6077b67`) — fake adapter contract fixture (`FakeTransportFixture`, five typed `SubmissionOutcome` contracts, `.invalid` fixture domains)
- **Related Architecture & Contracts:** [ADR-001-TransportBoundary.md](ADR-001-TransportBoundary.md), [CORE_CONTRACT.md](../../docs/CORE_CONTRACT.md), [Transport_Contract.md](../../docs/Transport_Contract.md), [ProprietaryMtaProtocol.md](ProprietaryMtaProtocol.md)
- **Downstream Implementation Targets:**
  - `MLR-0239`: `services/mailer/tests/Mailer.Tests/Fixtures/ProprietaryMta/DurableSpool.cs`, `services/mailer/tests/Mailer.Tests/MtaSpoolTests.cs`
  - `MLR-0240`: `services/mailer/tests/Mailer.Tests/Fixtures/ProprietaryMta/DeliveryScheduler.cs`, `services/mailer/tests/Mailer.Tests/MtaSchedulerTests.cs`

---

## 1. Scope and Local-Only Boundary

This document specifies the local durable spool format and acceptance-point contract for Mailer's proprietary MTA feasibility track (`MLR-0238`), defining the storage invariants, crash recovery, bounded concurrency, and retry/expiry semantics for the downstream test-only prototype in `MLR-0239` and scheduler prototype in `MLR-0240`.

- **Fixture-owned scratch directory boundary:** All spool state resides inside a test-owned temporary directory (e.g., `Path.GetTempPath()` per-test isolated directory) using synthetic data and non-routable `.invalid` recipient domains (`FakeTransportFixture`).
- **No runtime or deployment wiring:** No types or registrations are added to `Mailer.Api`, `Mailer.Worker` (`Program.cs`), `Mailer.Domain`, `Mailer.Application`, `Mailer.Ports`, or release/Docker/deployment configurations.
- **Layering (`ADR-001-TransportBoundary.md`):** Core domain and application layers remain independent of spool file layouts and SMTP framing. Any future production adapter maps spool outcomes strictly through `Mailer.Ports` (`SubmissionResult`, `SubmissionOutcome`, `ReconcileResult`).
- **Future qualification (explicitly out of scope):** Remote SMTP delivery (public DNS/MX resolution, outbound internet egress, remote TLS/MTA-STS/DANE), DSN generation/parsing, and production service operations (daemon supervision, monitoring, disk-tier tuning, live credentials) are deferred to later gated qualification stories (`G6_DECISION`, `EXTERNAL_ACTIVATION`, `PROPRIETARY_FEASIBILITY`, `G7A_SIGNOFF`).

---

## 2. Atomic Commit Before Acceptance

Consistent with `ProprietaryMtaProtocol.md` Section 4 (`PrivateSmtpCommitDecision`), an SMTP `250 2.0.0 Ok: queued as <receiptId>` response is a **durable responsibility transfer**. The spool must never acknowledge acceptance before the message envelope, immutable MIME payload, and versioned provenance are durably persisted.

### 2.1 Directory Layout

Within a fixture-owned root directory `<spoolRoot>`, state is partitioned into explicit lifecycle subdirectories:

```text
<spoolRoot>/
  staging/       # Uncommitted write-in-progress entries (<txId>.tmp/)
  active/        # Durably committed entries ready for or awaiting dispatch (<spoolId>/)
  inflight/      # Entries currently leased by a delivery worker (<spoolId>/)
  quarantine/    # Ambiguous post-handoff (Unknown) or integrity-failed entries (<spoolId>/)
  deadletter/    # Terminal permanent-failure or expired entries (<spoolId>/)
  completed/     # Optional bounded archive of accepted-by-peer receipts (<spoolId>/)
```

Each committed `<spoolId>/` directory contains exactly two immutable/atomic files:
- `payload.eml` — exact unstuffed `RenderedMime` bytes (`PrivateSmtpEnvelope.UnstuffedMime`), never rewritten after commit.
- `meta.json` — UTF-8 JSON provenance and state record (Section 3), written atomically via temp-file + `Flush(flushToDisk: true)` + atomic `File.Move(..., overwrite: true)` on state transitions.

### 2.2 Two-Phase Commit Protocol (Pre-250 Acceptance Point)

1. **Pre-commit admission checks:** Before writing to `staging/`, verify:
   - `payload.Length <= MaxMessageBytes` (`262,144` bytes / `256 KiB`).
   - Current committed + staged entry count `< MaxSpoolEntries` and total bytes + `payload.Length <= MaxSpoolBytes`.
   - `ExpiresAtUtc > nowUtc` (expired messages are rejected before commit).
   - Single-recipient envelope (`RcptTo` is a single valid mailbox; `.invalid` domain enforced in local fixtures).
   - `AttemptId` is not already committed in `active/`, `inflight/`, `quarantine/`, or `completed/` (idempotent duplicate detection returns existing `SpoolId` / `ReceiptId` or rejects conflicting hash).
2. **Stage & flush:** Create `staging/<txId>.tmp/`, write `payload.eml` and `meta.json` (with `ContentHash` = lowercase hex SHA-256 of `payload.eml`), and call `Flush(flushToDisk: true)` on both file streams.
3. **Atomic promotion (the acceptance point):** Atomically move `staging/<txId>.tmp/` to `active/<spoolId>/`. This directory move is the single **durable acceptance point**.
4. **Emit `250` only after promotion:** Only after step 3 succeeds may the receiving session return `PrivateSmtpCommitDecision.Accept(receiptId)`.
5. **Pre-commit rollback on fault:** Any failure in steps 1–3 (capacity exceeded, I/O exception, cancellation, or injected pre-commit fault) deletes `staging/<txId>.tmp/` if present and returns a transient/size rejection (`451`/`452`/`552`), leaving **zero** durable state in `active/`.
6. **Post-commit / pre-reply fault:** If step 3 succeeds and the server/fixture crashes or drops the connection before the client reads `250` (`PrivateSmtpCommitDecision.DropAfterDot()` -> `CommitPending` -> `AmbiguousUnknown`), the committed entry remains safely in `active/` with its `SpoolId` and `AttemptId`, allowing `ITransportReconciler` to prove acceptance (`FoundAccepted`) without duplicate enqueueing.

---

## 3. Versioned Provenance

Every `meta.json` record carries an explicit schema version and immutable provenance metadata so restarts, migrations, and forensic reconciliation never rely on implicit defaults.

### 3.1 Schema Contract (`SpoolFormatVersion = 1`)

| Field | Mutability | Description |
|---|---|---|
| `formatVersion` | Immutable | Integer schema version (`1`). Readers fail closed (quarantine) on unknown or unsupported versions. |
| `spoolId` | Immutable | Opaque unique spool entry identifier (e.g., sortable ULID/GUIDv7 string). |
| `receiptId` | Immutable | Opaque external receipt token returned in SMTP `250` (`2.0.0 Ok: queued as <receiptId>`). |
| `attemptId` | Immutable | Core `AttemptId` correlation token (`TransportSubmission.AttemptId`). |
| `recipientId` | Immutable | Core `RecipientId` correlation token (single-recipient invariant). |
| `messageId` | Immutable | Core logical `MessageId` (not the MIME `Message-ID` header, which remains untouched in `payload.eml`). |
| `tenantId` | Immutable | Opaque logical `TenantId` (never raw credentials or secret refs). |
| `routeVersionId` | Immutable | Pinned `RouteVersionId` at admission (`Transport_Contract.md`). |
| `senderIdentityId` | Immutable | Logical `SenderIdentityId` used to derive `MAIL FROM`. |
| `mailFrom` | Immutable | Validated SMTP reverse-path (`MAIL FROM`). |
| `rcptTo` | Immutable | Single validated SMTP forward-path (`RCPT TO`). |
| `contentHash` | Immutable | Lowercase hex SHA-256 of `payload.eml` bytes. |
| `payloadBytes` | Immutable | Exact byte length of `payload.eml` (`0 < payloadBytes <= 262144`). |
| `createdAtUtc` | Immutable | UTC timestamp when the spool entry was committed. |
| `expiresAtUtc` | Immutable | Hard delivery expiry UTC timestamp (`CORE_CONTRACT.md`). |
| `state` | Mutable | Lifecycle state: `Active`, `InFlight`, `QuarantinedUnknown`, `Completed`, `DeadLetter`, `Corrupt`. |
| `fencingToken` | Mutable | Monotonically increasing `long` incremented on every lease acquisition or crash recovery. |
| `attemptCount` | Mutable | Number of delivery attempts started (`0` at commit). |
| `nextAttemptAtUtc` | Mutable | Earliest UTC time the scheduler may lease this entry. |
| `leaseOwner` | Mutable | Opaque worker instance ID while `InFlight`; `null` otherwise. |
| `leaseExpiresAtUtc` | Mutable | UTC lease deadline while `InFlight`; `null` otherwise. |
| `lastPhaseEvidence` | Mutable | Redacted phase/outcome code (e.g., `smtp_pre_data_451`, `commit_pending_eof`). Never contains secrets or raw payloads. |

### 3.2 Integrity Verification

On every spool load or lease acquisition:
- Validate `formatVersion == 1`, required non-empty identifiers, and `payloadBytes == new FileInfo(payloadPath).Length`.
- Recompute SHA-256 over `payload.eml` and verify equality with `contentHash`.
- Any mismatch or missing file transitions the entry to `quarantine/` with `state = Corrupt` and `lastPhaseEvidence = "spool_integrity_mismatch"` — it is never silently repaired or dispatched.

---

## 4. Bounded Concurrency and Fencing

Spool operations enforce strict resource and concurrency bounds to prevent disk exhaustion, lock contention, and split-brain duplicate delivery:

1. **Capacity bounds (fail-closed):**
   - `MaxSpoolEntries`: hard cap on total entries across `active/` + `inflight/` + `quarantine/`.
   - `MaxSpoolBytes`: hard cap on total payload bytes across `active/` + `inflight/` + `quarantine/`.
   - `MaxMessageBytes`: `262,144` bytes (`256 KiB`), matching `IntakeLimits.DefaultMaxComposedMessageBytes`.
   - Exceeding any bound refuses new commits with `452 4.5.3` (`NotAcceptedTransient`) before touching `active/`.
2. **Bounded worker concurrency:**
   - Admission/commit writers and delivery workers are gated by bounded `SemaphoreSlim` slots (`MaxConcurrentCommits`, `MaxConcurrentDeliveries`).
   - Per-destination concurrency caps (for `MLR-0240` scheduler) prevent one slow domain from starving other queued entries.
3. **Fenced leases (`FencingToken`):**
   - Leasing an `active/` entry atomically increments `fencingToken`, sets `state = InFlight`, sets `leaseOwner` and `leaseExpiresAtUtc`, writes `meta.json.tmp` -> `Flush(flushToDisk: true)` -> `File.Move`, and moves the entry directory to `inflight/<spoolId>/`.
   - Completion, retry rescheduling, or dead-lettering requires matching `(spoolId, fencingToken)`. A stale worker whose lease expired and was recovered by another worker fails its state update with a fencing conflict and aborts without mutating the entry.

---

## 5. Crash Recovery and Restart Reconciliation

Upon startup or recovery scan (`RecoverAsync`), the spool executes a deterministic, idempotent pass over `<spoolRoot>`:

| Directory / Condition | Recovery Action | Rationale |
|---|---|---|
| `staging/<txId>.tmp/` | Delete directory recursively. | Entry was never promoted to `active/`; `250` was never sent. Safe rollback. |
| `active/<spoolId>/` | Verify `meta.json` + `payload.eml` integrity; if invalid, move to `quarantine/` (`Corrupt`). Otherwise leave ready in `active/`. | Durably committed; eligible for scheduled delivery. |
| `inflight/<spoolId>/` with `leaseExpiresAtUtc > nowUtc` | Leave untouched if lease is still valid (owned by live worker). | Prevents stealing active work. |
| `inflight/<spoolId>/` with `leaseExpiresAtUtc <= nowUtc` (or explicit crash-recovery mode for dead owner) | Increment `fencingToken`, clear `leaseOwner`/`leaseExpiresAtUtc`. If `lastPhaseEvidence` indicates post-`<CRLF>.<CRLF>` ambiguity (`CommitPending`), move to `quarantine/` (`QuarantinedUnknown`). Otherwise, if `expiresAtUtc <= nowUtc` or `attemptCount >= MaxAttempts`, move to `deadletter/`; else move back to `active/` for retry. | Prevents duplicate blind resend after ambiguous handoff while recovering proven pre-handoff crashes. |
| Duplicate `AttemptId` on re-commit | If `AttemptId` already exists with matching `contentHash`, return existing `SpoolId`/`ReceiptId` without creating a second entry; if hash differs, reject as conflict. | Preserves idempotency across client/worker restarts. |

---

## 6. Retry and Expiry Semantics

Delivery scheduling (`MLR-0240`) and spool state transitions follow `CORE_CONTRACT.md` and `Transport_Contract.md`:

### 6.1 Outcome Mapping

| Observed Delivery Outcome | Spool Transition | Retryable? |
|---|---|---|
| `SubmissionOutcome.AcceptedByTransport` | Move to `completed/` (`state = Completed`), record opaque peer receipt. | No (terminal success; downstream peer owns delivery). |
| `SubmissionOutcome.NotAcceptedTransient` (proven pre-`<CRLF>.<CRLF>` `4xx` or pre-dot disconnect/timeout) | Increment `attemptCount`. If `attemptCount < MaxAttempts` and `nextAttemptAtUtc < expiresAtUtc`, compute backoff and move to `active/`; else move to `deadletter/`. | Yes, strictly within `MaxAttempts` and `ExpiresAtUtc`. |
| `SubmissionOutcome.NotAcceptedPermanent` (`5xx`) or `SubmissionOutcome.PolicyBlocked` | Move immediately to `deadletter/` (`state = DeadLetter`). | No (terminal rejection). |
| `SubmissionOutcome.Unknown` (post-`<CRLF>.<CRLF>` EOF/timeout/crash) | Move immediately to `quarantine/` (`state = QuarantinedUnknown`). | **Never** auto-retried. Unlocked only by explicit `ITransportReconciler` `ProvenNotAccepted` evidence. |

### 6.2 Backoff and Expiry Rules

- **Bounded exponential backoff:** `delay = min(MaxRetryDelay, BaseRetryDelay * 2^(attemptCount - 1)) + jitter`, where `jitter` is deterministic/injectable in tests (`TimeProvider` / clock abstraction).
- **Hard expiry (`ExpiresAtUtc`):**
  - Checked at commit time (expired messages are rejected before staging).
  - Checked immediately before leasing and before opening a transport session (`nowUtc >= expiresAtUtc` -> move to `deadletter/` with `lastPhaseEvidence = "expired_before_dispatch"`).
  - Checked after transient failure: if `nowUtc + delay >= expiresAtUtc`, do not schedule another retry; move immediately to `deadletter/`.

---

## 7. Future Qualification Prerequisites (Non-Goals for Local Track)

Local fixture verification (`MLR-0238`, `MLR-0239`, `MLR-0240`) proves spool durability, fencing, crash recovery, capacity bounds, and scheduler state transitions in isolation. The following remain **unqualified** until separate owner-gated stories pass:

1. **Remote delivery & egress:** Public DNS/MX resolution, SSRF/private-IP egress guards, outbound TLS/MTA-STS/DANE negotiation, IP warm-up, SPF/DKIM/DMARC alignment, and destination MX rate adaptation.
2. **DSN generation & bounce handling:** Generating RFC 3464 delivery status notifications for terminally dead-lettered/expired messages and feeding them back through `ITransportEventNormalizer`.
3. **Production service operations:** Filesystem mount/fsync guarantees on target OS volumes, disk-full alerting, dead-letter retention/purging, metrics/tracing, and `Mailer.Worker` `Program.cs` composition-root registration.

---

## 8. Verification & Evidence Record

- **Exact scope:** `autopilot/projects/mailer/backend/architecture/ProprietarySpoolDesign.md` only (design specification; no runtime code, `Program.cs` registration, or deployment wiring modified).
- **Inspected source, decision, and receipt references:**
  - `autopilot/projects/mailer/agent-packages/gated/mlr-0238.md` (story brief and acceptance criteria)
  - `autopilot/projects/mailer/governance/decisions/local-parallel-backlog.json` (`MAILER_LOCAL_PARALLEL_BACKLOG`, `MLR-0238`, `MLR-0239`, `MLR-0240`)
  - `autopilot/projects/mailer/agent-packages/gated/mlr-0237.md` & `MLR-0237` receipt (`10890731f009fa5ca7d08f54c4af47044e4a9b75`)
  - `services/mailer/tests/Mailer.Tests/Fixtures/ProprietaryMta/PrivateSmtpSession.cs` (`SmtpSessionState`, `PrivateSmtpEnvelope`, `PrivateSmtpCommitDecision`)
  - `autopilot/projects/mailer/backend/architecture/ProprietaryMtaProtocol.md` (`MLR-0236`)
  - `autopilot/projects/mailer/docs/CORE_CONTRACT.md` & `autopilot/projects/mailer/docs/Transport_Contract.md`
  - `autopilot/projects/mailer/backend/architecture/ADR-001-TransportBoundary.md`
- **Verification checks:** `git diff --check` and redacted staged secret scan (`gitleaks`) run on the scoped commit; exact artifact inspected against all `MLR-0238` acceptance criteria (atomic commit before acceptance, versioned provenance, bounded concurrency, crash recovery, retry/expiry semantics, and future qualification boundaries).
- **Untested conditions:** No runtime spool code (`DurableSpool.cs` is deferred to `MLR-0239`), no live filesystem volume benchmarks, no remote SMTP delivery, no DSN generation, and no production service operations were executed.
