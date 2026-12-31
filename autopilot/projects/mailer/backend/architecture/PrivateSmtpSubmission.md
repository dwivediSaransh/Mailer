# Private Authenticated SMTP Submission Fixture (Local Design)

- **Status:** Proposed (local design specification)
- **Date:** 2026-12-31
- **Story:** `MLR-0192`
- **Gate:** `MAILER_LOCAL_OPTIONAL_20261231` ([local-parallel-backlog.json](../../governance/decisions/local-parallel-backlog.json))
- **Predecessor Receipts (Done):**
  - `MLR-0064` (`89cfcc48d2a8a9a0c22484864ebbf1daa6077b67`) — fake adapter contract fixture (`FakeTransportFixture`, `FakeContractTests`, `.invalid` fixture domains, zero network/socket fields)
  - `MLR-0050` (`1c95cecae460ad74a2d63f1b84ffe4680012c3bc`) — intake limits and quota policy (`IntakeLimits`, `QuotaPolicy`, `QuotaPolicyTests`)
  - `MLR-0158` (`a620ba59426656ec4249afae37011603a4673f81`) — per-item durable intake transaction (`IIntakeTransaction`, `IIntakeStore`, `MessageIntakeService`, `IntakeStore`, `QuotaReservationStore`)
- **Related Architecture & Contracts:** [ADR-001-TransportBoundary.md](ADR-001-TransportBoundary.md), [CORE_CONTRACT.md](../../docs/CORE_CONTRACT.md), [PublicSmtpSubmission.md](PublicSmtpSubmission.md)
- **Downstream Implementation Target:** `MLR-0193` (`services/mailer/src/Mailer.Infrastructure/SmtpSubmissionHandler.cs`, `services/mailer/tests/Mailer.Tests/PrivateSmtpIngressTests.cs`)

---

## 1. Scope and Local-Only Boundary

This document specifies the local authenticated private SMTP ingress fixture for Mailer so that `MLR-0193` can implement and verify authenticated, stream-scoped SMTP submission without live email delivery, public listeners, or provider credentials.

- **Local-only execution:** The fixture operates in-process over streams or on an opt-in isolated loopback listener (`127.0.0.1` with an ephemeral test port) using synthetic data, `.invalid` recipient domains (`FakeTransportFixture`), and `Mailer.Transport.Fake`.
- **Separation of concerns:** Actual app selection and service activation remain separate governance and runtime decisions. This fixture does **not** select production apps, activate external services, wire listeners into `Program.cs` runtime registration, or modify release/deployment configuration.
- **Prohibited actions:** No real recipient addresses or credentials, no provider accounts, no DNS writes, no external MTA installation, no public `0.0.0.0` listeners, and no live SES/SMTP egress.
- **Layering (`ADR-001-TransportBoundary.md`):** SMTP protocol framing and session state live in `Mailer.Infrastructure` (`SmtpSubmissionHandler.cs`). `Mailer.Domain`, `Mailer.Application`, `Mailer.Ports`, and `Mailer.Contracts` remain free of SMTP protocol or socket types.

---

## 2. TLS Enforcement

All private SMTP submission requires transport encryption before any authentication credentials or message envelope commands are accepted.

- **Supported modes:** Implicit TLS or explicit `STARTTLS` on the isolated loopback / in-memory stream fixture. Unencrypted plaintext submission is never permitted.
- **Pre-TLS command gating:** On a `STARTTLS` session, `EHLO` advertises `STARTTLS` and `SIZE 262144` only, and **must not** advertise `AUTH`. Any `AUTH`, `MAIL FROM`, or `RCPT TO` issued before TLS handshake completion is rejected with `530 5.7.0 Must issue a STARTTLS command first`.
- **Minimum protocol:** Require TLS 1.2 or TLS 1.3; reject SSLv3, TLS 1.0, TLS 1.1, and null/export ciphers.
- **Post-`STARTTLS` state reset:** Discard all pre-TLS `EHLO` session state upon handshake completion and require a fresh `EHLO` over the encrypted stream before advertising `AUTH PLAIN` / `AUTH LOGIN`.
- **Fixture certificates:** Local tests (`MLR-0193`) use an ephemeral in-memory self-signed loopback certificate; no production certificate or persistent key store is used.

---

## 3. Authentication

Authentication binds the SMTP session to a single server-issued credential grant and fails closed on any invalid or ambiguous input.

- **Mechanisms:** `AUTH PLAIN` (RFC 4616) and `AUTH LOGIN` over TLS only. Any `MAIL FROM` or `RCPT TO` on an unauthenticated session is rejected with `530 5.7.0 Authentication required`.
- **Credential verification:** Validate the presented secret using Mailer's server-issued credential contracts (`IApiCredentialLookup` and `ApiCredentialVerifier`, matching `ApiKeyAuthenticationHandler`). Do not use hardcoded static passwords, shared global secrets, or cleartext credential logging.
- **Fail-closed rejections:** Missing, malformed, unknown, expired, or revoked credentials return `535 5.7.8 Authentication credentials invalid` and leave the session unauthenticated with no partial tenant/app/stream context.
- **Duplicate `AUTH`:** Reject `AUTH` if the session is already authenticated (`503 5.5.1 Already authenticated`).

---

## 4. Tenant, App, and Stream Resolution

Tenancy and stream scope are strictly server-derived from the verified credential grant, matching `ApiKeyAuthenticationHandler` and `RequestScope.FromServerGrant`.

- **Authoritative scope:** Derive `Scope` (`TenantId`, `AppId`, `StreamId`) solely from the verified `ApiCredential` grant. Client-supplied `EHLO` domains, `MAIL FROM` addresses, MIME `From:` headers, or custom `X-*` headers **cannot** select, override, or escalate tenant, app, or stream.
- **App selection & activation boundary:** Actual app selection and service activation remain separate; the fixture checks that the credential's `Scope` is active and authorized for private submission without coupling to runtime service-activation workflows.
- **Sender authorization:** Verify that the authenticated `Scope` owns a verified `SenderIdentity` matching both the envelope `MAIL FROM` and MIME `From:` address. Unverified or cross-scope senders fail closed with `550 5.7.1 Sender not authorized for authenticated scope`.

---

## 5. Relay Abuse Rejection

The fixture models a closed, authenticated private submission boundary, never an open relay or public MX.

- **Authentication gate:** Unauthenticated sessions cannot issue `MAIL FROM`, `RCPT TO`, or `DATA` (`530 5.7.0`).
- **Null reverse-path denial:** Reject `MAIL FROM:<>` on authenticated submission (`550 5.7.1 Null sender not permitted for submission`).
- **Address & routing hygiene:** Reject source-routed addresses (`@a,@b:user@c`), percent-hack forms (`user%target@relay`), malformed local-parts/domains (`553 5.1.3` / `501 5.1.3`), and control characters or CR/LF injection in SMTP command arguments (`501 5.5.4`).
- **MIME line-ending hygiene:** Reject bare `CR` or bare `LF` line endings inside `DATA` to prevent SMTP smuggling (`550 5.6.0` / `501 5.5.4`).
- **External relay denial (local fixture guard):** In the local fixture (`MLR-0064`), only non-routable `.invalid` recipient domains (e.g., `accepted.invalid`, `throttled.invalid`, `terminal-reject.invalid`, `policy-blocked.invalid`, `ambiguous.invalid`) are permitted. Any non-`.invalid` external domain is rejected with `550 5.7.1 Local fixture accepts .invalid domains only`, preventing accidental external relay and allowing deterministic relay-denial tests in `MLR-0193`.
- **Suppression & abuse holds:** Respect per-scope `SuppressionRecord`s and hold states before dispatch; suppressed or policy-blocked recipients do not bypass intake/dispatch policy.

---

## 6. Quotas and Intake Limits

Every SMTP transaction enforces `IntakeLimits` (`MLR-0050`) and atomic per-stream quota reservation (`MLR-0158`) before durable acceptance.

| Policy / Limit | Value / Behavior | Source Reference |
|---|---|---|
| Max recipients per transaction | `10` (`IntakeLimits.DefaultMaxRecipients`) | `IntakeLimits.cs` |
| Max composed MIME message size | `256 KiB` (`262144` bytes, `IntakeLimits.DefaultMaxComposedMessageBytes`) | `IntakeLimits.cs` |
| Expiry window | `10 min` default, `24 h` max (`DefaultExpiry` / `MaxExpiry`) | `IntakeLimits.cs` |
| Quota unit accounting | `1` unit per accepted `RCPT TO` (`units == recipientCount`) | `QuotaPolicy.cs`, `MLR-0158` |
| Quota retry hint | `30 s` (`IntakeLimits.DefaultQuotaRetryAfterSeconds`) | `IntakeLimits.cs`, `QuotaPolicy.cs` |

- **`SIZE` enforcement:** `EHLO` advertises `SIZE 262144`. `MAIL FROM ... SIZE=<n>` exceeding `262144` is rejected immediately with `552 5.3.4 Message size exceeds fixed maximum message size`. During `DATA`, the stream reader enforces a hard `262144`-byte cap and aborts with `552 5.3.4` without buffering unbounded payloads.
- **Recipient cap:** An 11th `RCPT TO` in the same transaction is rejected with `452 4.5.3 Too many recipients` without persisting partial state. At least one valid `RCPT TO` is required before `DATA` (`503 5.5.1 No valid recipients`).
- **MIME header requirements:** `DATA` must contain valid `From`, `Subject`, `Date`, `Message-ID`, and at least one `To` or `Cc` header; `RCPT TO` remains the sole authority for delivery targets and quota units, and `Bcc:` headers are stripped or rejected so blind recipients are not leaked.
- **Atomic quota reservation:** Reserve `recipientCount` units via `IIntakeQuota.ReserveAsync` (`QuotaReservationStore`) inside the same `IIntakeTransaction` as message persistence (`MLR-0158`).
- **Quota exhaustion:** When `QuotaPolicy.Evaluate` rejects with `IntakePolicyDecisionKind.QuotaExceeded`, roll back the transaction (zero durable message, outbox, or quota rows written) and return `452 4.7.1 Quota exceeded; retry after 30s`.

---

## 7. Durable Intake and Commit Boundary

An SMTP `250` reply is a durability guarantee aligned with `MessageIntakeService` (`MLR-0158`).

- **Single atomic transaction:** Upon receiving `<CRLF>.<CRLF>`, execute one `IIntakeTransaction` (`IntakeStore.ExecuteInTransactionAsync`) that atomically commits:
  1. Logical message and recipient records
  2. `QuotaReservation` (`QuotaReservationStore`)
  3. Scoped idempotency record keyed by `(Scope, canonical Message-ID / content hash)`
  4. Pending outbox / `DispatchEnqueue` row
- **Post-commit `250` only:** Return `250 2.0.0 Ok: queued as <MessageId>` **only after** `IIntakeTransaction` commits successfully.
- **Zero-orphan rollback:** Any validation failure, quota denial, or store exception before commit rolls back the transaction so no orphan quota reservation or outbox row exists.
- **Idempotent replay:** A retry under the same `Scope`, `Message-ID`, and identical canonical content hash resolves to `IntakeDecision.Duplicate` and returns `250 2.0.0 Ok: queued as <ExistingMessageId>` without charging new quota. Reusing the same `Message-ID` with different content resolves to `IntakeDecision.Conflict` and is rejected with `550 5.7.1 Idempotency conflict`.

---

## 8. Pre-Accept vs. Ambiguous Post-DATA Failure

The fixture explicitly separates deterministic pre-accept rejections from ambiguous failures at or after the `DATA` commit boundary:

| Failure Phase | Condition | SMTP / System Behavior | Durability & Retry Semantics |
|---|---|---|---|
| **Pre-accept (protocol / auth / relay / envelope)** | Missing TLS, invalid `AUTH`, cross-scope sender, external non-`.invalid` domain, >10 `RCPT TO`, `SIZE` > 256 KiB, invalid MIME | Immediate `5xx` (or `452 4.5.3` for recipient cap); `IIntakeTransaction` is never started or is rolled back | Zero durable rows, zero quota charged; caller must fix input (or trim recipients) |
| **Pre-accept (quota exhausted)** | `QuotaPolicy` denies (`QuotaExceeded`) | Roll back `IIntakeTransaction`; return `452 4.7.1 Quota exceeded; retry after 30s` | Zero durable rows, zero quota charged; safe to retry after `30s` |
| **Pre-accept (store / lookup unavailable)** | Credential store or database unavailable before commit begins | Return `451 4.3.0 Temporary local error; try again later` | Zero durable rows; safe for client to retry |
| **Ambiguous post-DATA (commit boundary)** | Client disconnect, socket reset, or timeout during `IIntakeTransaction` commit after `<CRLF>.<CRLF>` | Never fabricate `250`; transaction either commits atomically or rolls back cleanly | Client retries with same `Message-ID` and canonical payload; idempotency returns `250` with existing `MessageId` if already committed, or commits cleanly if rolled back |
| **Ambiguous post-commit (downstream transport)** | `250` already returned; downstream `Mailer.Ports` / `FakeTransportFixture` (`ambiguous.invalid`) yields `SubmissionOutcome.Unknown` | Quarantined in outbox/dispatch layer (`ADR-001-TransportBoundary.md`) | Never blindly retried or failed over unless reconciliation proves `ReconciliationResult.ProvenNotAccepted` |

- **Non-leaking replies:** All `4xx`/`5xx` SMTP responses must be non-sensitive and must never expose stack traces, SQL diagnostics, internal hostnames, credentials, or whether a foreign tenant/app/stream exists.

---

## 9. Verification & Evidence Record

- **Scope:** Only `autopilot/projects/mailer/backend/architecture/PrivateSmtpSubmission.md` (design specification; no runtime code, host registration, or deployment wiring modified).
- **Verified references:** Inspected `AGENTS.md`, `local-parallel-backlog.json`, `mlr-0192.md`, `mlr-0193.md`, `ADR-001-TransportBoundary.md`, `PublicSmtpSubmission.md`, `ApiKeyAuthenticationHandler.cs`, `IntakeLimits.cs`, `QuotaPolicy.cs`, `IIntakeStore.cs`, `MessageIntakeService.cs`, `FakeTransportFixture.cs`, and predecessor receipts `MLR-0064`, `MLR-0050`, and `MLR-0158`.
- **Untested conditions:** No live SMTP listener, public network egress, real TLS certificates, DNS writes, or real SES/SMTP delivery were executed (`MAILER_LOCAL_OPTIONAL_20261231` local-only boundary).
