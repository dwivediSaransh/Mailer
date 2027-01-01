# Public Authenticated SMTP Submission Contract (Local Design)

- **Status:** Proposed (local design specification)
- **Date:** 2026-12-31
- **Story:** `MLR-0211` (Parent V3 `10.09`, Wave `W5`, Role `A02`)
- **Gate:** `MAILER_LOCAL_PARALLEL_BACKLOG` ([local-parallel-backlog.json](../../governance/decisions/local-parallel-backlog.json))
- **Predecessor Receipts (Done):**
  - `MLR-0197` (`ab2bcd7c27ce79ab2ff87dbdc936fc11fb006a12`) — internal/external tenant separation (`ExternalReputationPolicy`, `DeveloperKeyEndpoints`, isolated usage ledger)
  - `MLR-0064` (`89cfcc48d2a8a9a0c22484864ebbf1daa6077b67`) — fake adapter contract fixture (`FakeTransportFixture`, `FakeContractTests`, `.invalid` fixture domains, zero network/socket fields)
  - `MLR-0050` (`1c95cecae460ad74a2d63f1b84ffe4680012c3bc`) — intake limits and quota policy (`IntakeLimits`, `QuotaPolicy`, `QuotaPolicyTests`)
  - `MLR-0158` (`a620ba59426656ec4249afae37011603a4673f81`) — per-item durable intake transaction (`IIntakeTransaction`, `MessageIntakeService`, `IntakeStore`, `QuotaReservationStore`)
- **Related Architecture & Contracts:** [ADR-001-TransportBoundary.md](ADR-001-TransportBoundary.md), [CORE_CONTRACT.md](../../docs/CORE_CONTRACT.md), [CustomerPortalPlan.md](CustomerPortalPlan.md)

---

## 1. Scope and Local-Only Boundary

This document specifies the authenticated SMTP submission (MSA) ingress contract for Mailer so that local fixture implementation (`MLR-0212`) can be verified without real email delivery, public listeners, or provider credentials.

- **Local-only execution:** Implementations target in-process streams or isolated loopback fixtures using synthetic data, `.invalid` recipient domains (`MLR-0064`), and `Mailer.Transport.Fake`.
- **Out of scope:** Runtime host registration, release/deployment wiring, external MTA installation, public `0.0.0.0` listeners, DNS writes, real credentials, and live SES/SMTP egress.
- **Layering (`ADR-001-TransportBoundary.md`):** SMTP protocol framing belongs in `Mailer.Infrastructure` (with host wiring only when explicitly gated). `Mailer.Domain`, `Mailer.Application`, `Mailer.Ports`, and `Mailer.Contracts` remain free of SMTP SDKs or protocol types.

---

## 2. TLS

All authenticated SMTP submission requires transport encryption before any credential or message envelope is accepted.

- **Submission modes:** Support implicit TLS (port 465 semantics) and explicit `STARTTLS` (port 587 semantics) on isolated loopback fixtures. Plaintext submission is never permitted.
- **Pre-TLS enforcement:** On a `STARTTLS` listener, `EHLO` advertises `STARTTLS` and `SIZE`, and **must not** advertise `AUTH`. Any `AUTH`, `MAIL FROM`, or `RCPT TO` command before TLS handshake completion is rejected with `530 5.7.0 Must issue a STARTTLS command first`.
- **Protocol minimum:** Enforce TLS 1.2 or TLS 1.3; disable SSLv3, TLS 1.0, TLS 1.1, and null/export ciphers.
- **Post-`STARTTLS` reset:** Discard any pre-TLS `EHLO` state and require a fresh `EHLO` after the TLS handshake completes, advertising `AUTH PLAIN` / `AUTH LOGIN` only over the encrypted stream.
- **Local fixture certificates:** Local tests (`MLR-0212`) use an in-memory or ephemeral loopback test certificate; no production certificate or public port binding is created.

---

## 3. Authentication

Authentication binds an SMTP session to a single server-issued credential grant and fails closed on any ambiguity.

- **Mechanisms:** `AUTH PLAIN` (RFC 4616) and `AUTH LOGIN` over TLS only. Anonymous or unauthenticated submission is rejected with `530 5.7.0 Authentication required`.
- **Credential verification:** Map the presented secret to Mailer's server-issued credential store (`IApiCredentialLookup` / `ApiCredentialVerifier`, matching `ApiKeyAuthenticationHandler`). Do not use static passwords, shared global secrets, or cleartext credential logs.
- **Fail-closed rejections:** Missing, malformed, unknown, expired, or revoked credentials return `535 5.7.8 Authentication credentials invalid` and leave the session unauthenticated with no partial tenant/app/stream context.
- **Re-authentication & pipelining:** Reject `AUTH` if already authenticated on the connection (`503 5.5.1 Already authenticated`).

---

## 4. Tenant, App, and Stream Resolution

Scope resolution is strictly server-derived from the authenticated credential, matching `ApiKeyAuthenticationHandler` and `RequestScope.FromServerGrant`.

- **Authoritative source:** Derive `Scope` (`TenantId`, `AppId`, `StreamId`) solely from the verified `ApiCredential` grant. Client-supplied `EHLO` domains, `MAIL FROM` addresses, `From:` headers, or custom `X-*` headers **cannot** select or override tenant, app, or stream.
- **Tenant & project isolation (`MLR-0197`):** Enforce `ExternalReputationPolicy` invariants—external projects must be active (`CustomerProject.IsActive && ExternalActivationEnabled`), must match the credential's `Scope`, and must never share route `InstanceId` or provider `(Account, Tenant)` boundaries with internal routes or other external projects.
- **Sender verification:** Verify that the authenticated `Scope` owns an active, verified `SenderIdentity` (`SenderVerificationStatus.Verified`) matching the envelope `MAIL FROM` and MIME `From:` address. Unverified or cross-scope senders fail closed with `550 5.7.1 Sender not authorized for authenticated scope`.

---

## 5. Quota and Intake Limits

Every SMTP transaction enforces `IntakeLimits` (`MLR-0050`) and atomic per-stream quota reservation (`MLR-0158`) before durable acceptance.

| Limit / Policy | Value / Behavior | Source Reference |
|---|---|---|
| Max recipients per transaction | `10` (`IntakeLimits.DefaultMaxRecipients`) | `IntakeLimits.cs` |
| Max composed MIME message size | `256 KiB` (`IntakeLimits.DefaultMaxComposedMessageBytes`) | `IntakeLimits.cs` |
| Expiry window | `10 min` default, `24 h` max (`DefaultExpiry` / `MaxExpiry`) | `IntakeLimits.cs` |
| Quota unit accounting | `1` unit per accepted `RCPT TO` (`units == recipientCount`) | `QuotaPolicy.cs`, `MLR-0158` |
| Quota retry hint | `30 s` (`IntakeLimits.DefaultQuotaRetryAfterSeconds`) | `IntakeLimits.cs`, `QuotaPolicy.cs` |

- **`SIZE` advertisement & streaming cap:** Advertise `SIZE 262144` in `EHLO`. Reject `MAIL FROM ... SIZE=<n>` above `262144` immediately with `552 5.3.4 Message size exceeds fixed maximum message size`. During `DATA`, stream bytes with a hard `262144`-byte cutoff and abort/reject with `552 5.3.4` if exceeded (never buffer unbounded payloads in memory).
- **Recipient cap:** Reject the 11th `RCPT TO` in a single transaction with `452 4.5.3 Too many recipients` (or `552 4.5.3` per policy), without persisting any partial state.
- **Atomic reservation:** Reserve quota via `IIntakeQuota.ReserveAsync` (`QuotaReservationStore`) inside the same `IIntakeTransaction` as message/outbox persistence (`MLR-0158`).
- **Quota exhaustion:** When `QuotaPolicy` denies for exhausted quota, roll back the transaction (zero durable rows written) and return `452 4.7.1 Quota exceeded; retry after 30s` (or `421 4.7.0` if connection throttling applies).

---

## 6. Relay Prevention

The endpoint is a closed, authenticated Message Submission Agent (MSA), never an open relay or MX.

- **No unauthenticated relay:** All `MAIL FROM` and `RCPT TO` commands require prior TLS + `AUTH`.
- **Sender ownership:** `MAIL FROM` must match a verified `SenderIdentity` inside the authenticated `Scope`. Null reverse-path (`MAIL FROM:<>`) is rejected on authenticated submission (`550 5.7.1 Null sender not permitted for submission`).
- **Address & routing hygiene:** Reject source-routed addresses (`@a,@b:user@c`), percent-hack forms (`user%target@relay`), and malformed local-parts/domains (`553 5.1.3` / `501 5.1.3`).
- **Abuse & suppression gates:** Check `PlatformAbuseHold`, `ProjectDisabled`, and per-scope `SuppressionRecord`s (`ExternalReputationPolicy`) before dispatch.
- **Local fixture guard:** In local tests (`MLR-0064`), only `.invalid` recipient domains are accepted; any non-`.invalid` domain in the local fixture is rejected (`550 5.7.1 Local fixture accepts .invalid domains only`).

---

## 7. Envelope versus MIME Validation

SMTP envelope commands and MIME headers are validated independently and reconciled before acceptance.

### 7.1 Envelope Validation (`MAIL FROM`, `RCPT TO`, `DATA` framing)
- Strict RFC 5321 mailbox syntax; reject whitespace, control characters, or CR/LF injection in any command argument (`501 5.5.4`).
- Require `1 <= recipientCount <= 10` before `DATA` (`503 5.5.1 No valid recipients` if `0`).
- `RCPT TO` is the sole authority for delivery targets and quota units; MIME `To:`, `Cc:`, and `Bcc:` headers never add delivery targets.

### 7.2 MIME Validation (`DATA` payload)
- Enforce `256 KiB` maximum size and RFC 5322 line/header structure.
- Require `From`, `Subject`, `Date`, `Message-ID`, and at least one address header (`To` or `Cc`).
- Reject multiple `From:` headers or a `From:` address that does not belong to the authenticated `Scope` and verified `SenderIdentity` (`550 5.7.1`).
- Reject bare `CR` or bare `LF` line endings (SMTP smuggling prevention, `550 5.6.0` / `501 5.5.4`).
- Strip or reject `Bcc:` headers so blind recipients are never leaked in stored/transmitted MIME.
- Preserve `CORE_CONTRACT.md` transactional boundary: initial local intake paths validate headers/bodies cleanly without executing attachments or unapproved raw-MIME pass-throughs outside the contract.

---

## 8. Durable Acceptance

An SMTP `250` acknowledgment is a durability guarantee, matching `MessageIntakeService` (`MLR-0158`).

- **Single transaction commit:** On `DATA` end-of-data (`<CRLF>.<CRLF>`), execute one `IIntakeTransaction` (`IntakeStore.ExecuteInTransactionAsync`) committing:
  1. Logical message and recipient records
  2. `QuotaReservation` (`QuotaReservationStore`)
  3. Idempotency record scoped to `(Scope, canonical Message-ID / content hash)`
  4. Pending outbox / `DispatchEnqueue` row
- **Acknowledge only after commit:** Return `250 2.0.0 Ok: queued as <MessageId>` **only** after `IIntakeTransaction` commits.
- **Zero-orphan rollback:** Any pre-commit validation failure, quota denial, or store exception rolls back the transaction so no orphan quota reservation or outbox row exists.
- **Idempotent replay:** If a client retries with the same `Scope`, `Message-ID`, and identical canonical content hash, return `250 2.0.0 Ok: queued as <ExistingMessageId>` without charging new quota (`IntakeDecision.Duplicate`); if the same `Message-ID` is reused with different content, reject with `550 5.7.1 Idempotency conflict` (`ApiProblem.IdempotencyConflict` equivalent).

---

## 9. Ambiguous Errors

Failure handling separates proven pre-commit failures, commit-boundary uncertainty, and downstream transport ambiguity:

- **Proven pre-commit store/dependency unavailability:** If the database or credential lookup is unavailable before commit begins, return `451 4.3.0 Temporary local error; try again later` (`ApiProblem.PrecommitUnavailable` equivalent) and write nothing.
- **Commit-boundary ambiguity (disconnect/timeout during `DATA` commit):** Never fabricate `250` if commit confirmation is lost. Clients retrying with the same `Message-ID` and canonical payload rely on scoped idempotency so the message is not double-queued or double-charged.
- **Downstream worker/transport ambiguity:** Once durably accepted (`250`), delivery runs asynchronously via `Mailer.Ports`. Ambiguous transport handoffs are quarantined as `SubmissionOutcome.Unknown` and never blindly retried or failed over unless reconciliation proves `ReconciliationResult.ProvenNotAccepted` (`ADR-001-TransportBoundary.md`, `CORE_CONTRACT.md`).
- **Non-leaking replies:** SMTP error text must never expose stack traces, SQL diagnostics, provider IDs, credentials, or whether a foreign tenant/project exists.

---

## 10. Public Deployment Prerequisites (Open Questions)

The following prerequisites remain **open questions** and must be resolved by explicit owner/gate decisions before any public SMTP listener or live deployment is enabled. **Note:** `MLR-0210` (AUP, privacy, and resale review) is currently `To Do`; this specification does **not** write, resolve, or assume any legal or acceptable-use decision from `MLR-0210`.

1. **Legal, AUP, and Resale Terms (`MLR-0210`):** What acceptable-use, privacy, anti-spam, and resale terms govern external SMTP submission tenants? *(Owned by `MLR-0210`; not assumed here.)*
2. **Public TLS Termination & Edge Proxy:** Will public ports 465/587 terminate TLS at an edge load balancer (e.g., PROXY protocol v2) or directly in `Mailer.Infrastructure`, and how will certificate issuance/SNI rotation be operated?
3. **Connection-Level Flood & Brute-Force Controls:** What per-IP connection limits, `AUTH` failure lockouts/tarpits, and automated `PlatformAbuseHold` escalation thresholds are required for public exposure?
4. **Provider & Staging Qualification (`MLR-0213`):** What end-to-end staging measurements (latency, throughput, SES/SMTP feedback normalization) are required before public beta signoff?
5. **Credential Capability Separation:** Should `ApiCredential` distinguish SMTP-submission-capable keys from HTTP-only keys in the customer portal (`CustomerPortalPlan.md`)?

---

## 11. Verification & Evidence Record

- **Scope:** Only `autopilot/projects/mailer/backend/architecture/PublicSmtpSubmission.md` (design specification; no runtime code or deployment wiring modified).
- **Tooling & checks:** Verified against `AGENTS.md`, `local-parallel-backlog.json`, `ADR-001-TransportBoundary.md`, `CORE_CONTRACT.md`, `ApiKeyAuthenticationHandler.cs`, `IntakeLimits.cs`, `QuotaPolicy.cs`, `ExternalReputationPolicy.cs`, `MessageIntakeService.cs`, `ApiProblem.cs`, and predecessor receipts `MLR-0197`, `MLR-0064`, `MLR-0050`, and `MLR-0158`.
- **Untested conditions:** No live SMTP listener, public network egress, real TLS certificates, DNS records, or real SES/provider delivery were executed (`MAILER_LOCAL_PARALLEL_BACKLOG` local-only boundary).
