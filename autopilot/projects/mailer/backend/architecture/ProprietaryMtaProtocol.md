# Fixture-Only Proprietary SMTP Session Contract (Local Design)

- **Status:** Proposed (local design specification)
- **Date:** 2026-12-31
- **Story:** `MLR-0236` (Parent V3 `14.02`, unit `1/2`, Wave `W7`, Role `A11`)
- **Gate:** `MAILER_LOCAL_PARALLEL_BACKLOG` ([local-parallel-backlog.json](../../governance/decisions/local-parallel-backlog.json))
- **Predecessor Receipts (Done):**
  - `MLR-0100` (`49c76d1741acf3da76252a94ba4cfdb80b60b65c`) — normalized feedback and migration conformance (`FeedbackConformanceTests`, `MimeComposer` `Message-ID` preservation, `Unknown` quarantine, route pinning, late-fact immutability)
  - `MLR-0064` (`89cfcc48d2a8a9a0c22484864ebbf1daa6077b67`) — fake adapter contract fixture (`FakeTransportFixture`, `FakeContractTests`, five typed `SubmissionOutcome` contracts, single-recipient `TransportSubmission`, `.invalid` fixture domains, zero network/socket fields)
  - `MLR-0099` (Done predecessor to `MLR-0100`) — private loopback SMTP fixture (`ScriptedSmtpFixture` bound to `127.0.0.1` ephemeral port `0`, `SmtpFixtureTests`)
- **Related Architecture & Contracts:** [ADR-001-TransportBoundary.md](ADR-001-TransportBoundary.md), [CORE_CONTRACT.md](../../docs/CORE_CONTRACT.md), [Transport_Contract.md](../../docs/Transport_Contract.md), [PrivateSmtpSubmission.md](PrivateSmtpSubmission.md), [PublicSmtpSubmission.md](PublicSmtpSubmission.md)
- **Downstream Implementation Target:** `MLR-0237` (`services/mailer/tests/Mailer.Tests/Fixtures/ProprietaryMta/PrivateSmtpSession.cs`, `services/mailer/tests/Mailer.Tests/MtaProtocolTests.cs`)

---

## 1. Scope and Local-Only Boundary

This document specifies a fixture-only proprietary SMTP session contract for Mailer's outbound/private MTA feasibility track (`MLR-0236`), providing the protocol state machine and failure-semantics contract for the downstream test harness in `MLR-0237`.

- **In-process / private loopback boundary:** The contract executes solely against an in-process stream/session boundary (`PrivateSmtpSession.cs`) or an isolated `127.0.0.1` loopback fixture (`ScriptedSmtpFixture`), using synthetic data and non-routable `.invalid` recipient domains (`FakeTransportFixture`: `accepted.invalid`, `throttled.invalid`, `terminal-reject.invalid`, `policy-blocked.invalid`, `ambiguous.invalid`).
- **No runtime or deployment wiring:** All implementations remain out of `Mailer.Api` / `Mailer.Worker` runtime registration (`Program.cs`) and out of release, Docker, or deployment configuration.
- **Layering (`ADR-001-TransportBoundary.md`):** `Mailer.Domain`, `Mailer.Application`, `Mailer.Ports`, and `Mailer.Contracts` remain free of SMTP protocol framing, socket types, and vendor SDKs. Any future proprietary MTA adapter maps protocol outcomes strictly into `Mailer.Ports` (`SubmissionResult`, `SubmissionOutcome`, `ReconcileResult`).
- **Prohibited actions:** No real recipient addresses or live credentials, no provider account access, no DNS queries or DNS writes, no external MTA service installation, no public `0.0.0.0` listeners, and no outbound internet egress.

---

## 2. Bounded Protocol States

An SMTP client/server session is modeled as a strict, finite, non-reentrant state machine with explicit transitions and fail-closed error handling. Invalid command ordering never mutates envelope or durability state.

### 2.1 State Diagram

```
  [Disconnected]
        │ (stream / loopback connect + 220 greeting)
        ▼
  [Connected] ──── EHLO/HELO ───► [Greeted]
                                      │
                     (optional STARTTLS in fixture)
                                      │
                                  MAIL FROM
                                      ▼
                                 [MailFrom]
                                      │
                                  RCPT TO (exactly 1 recipient per attempt)
                                      ▼
                                  [RcptTo]
                                      │
                                    DATA (354 intermediate)
                                      ▼
                                 [DataBody]
                                      │
                              <CRLF>.<CRLF>
                                      ▼
                              [CommitPending] ── durable accept ──► [Accepted250]
                                      │                                  │
                                      ├── 4xx/5xx ──► [Rejected]         ├── RSET ─► [Greeted]
                                      │                                  └── QUIT ─► [Closed]
                                      └── EOF/timeout ──► [AmbiguousUnknown]
```

### 2.2 State Rules and Legal Transitions

| State | Permitted Commands | Transition / Rejection Behavior |
|---|---|---|
| `Connected` | `EHLO` (or `HELO`), `QUIT`, `NOOP` | Awaits server `220` greeting before sending `EHLO`. Rejects `MAIL FROM`, `RCPT TO`, `DATA` with `503 5.5.1 Bad sequence of commands`. |
| `Greeted` | `STARTTLS` (if advertised), `MAIL FROM`, `RSET`, `NOOP`, `QUIT` | `STARTTLS` (when used) resets session back to `Greeted` only after TLS handshake and fresh `EHLO`. |
| `MailFrom` | `RCPT TO`, `RSET`, `NOOP`, `QUIT` | Holds validated reverse-path (`MAIL FROM:<...>`) and optional `SIZE=<n>`. Rejects duplicate `MAIL FROM` without `RSET` (`503 5.5.1`). |
| `RcptTo` | `DATA`, `RSET`, `NOOP`, `QUIT` | Holds **one** recipient per `TransportSubmission` attempt (`ADR-001-TransportBoundary.md`). Additional `RCPT TO` on the same outbound attempt is rejected (`452 4.5.3` / policy error) to preserve per-recipient outcome attribution. |
| `DataBody` | Streamed RFC 5322 MIME lines terminated by `<CRLF>.<CRLF>` | Server responds `354` to enter `DataBody`. Dot-stuffing is applied on send and unstuffed on receipt. |
| `CommitPending` | *(none — awaiting terminal reply)* | Entered immediately upon transmitting `<CRLF>.<CRLF>`. Terminal outcome is `250` (`Accepted250`), `4xx`/`5xx` (`Rejected`), or disconnect/timeout (`AmbiguousUnknown`). |
| `Accepted250` | `RSET`, `MAIL FROM` (if pipelined reuse allowed), `QUIT` | `250` is recorded with opaque receipt/queue ID; session may `RSET` to `Greeted` or `QUIT` (`221`) to `Closed`. |
| `Rejected` | `RSET`, `QUIT` | Transaction aborted cleanly; `RSET` returns to `Greeted` with zero retained envelope state. |
| `AmbiguousUnknown` | *(none — session tainted)* | Socket EOF, reset, or read timeout after `<CRLF>.<CRLF>` forces immediate session close; connection is never reused. |
| `Closed` | *(none)* | Terminal state after `QUIT`/`221` or transport fault. |

- **Strict state bounds:** Every command line, reply line, and transition count per session is bounded (see Section 5) so malformed peers cannot stall or loop the session.
- **No mid-transaction `RSET` ambiguity:** `RSET` is only valid before `<CRLF>.<CRLF>` is sent (`Greeted`, `MailFrom`, `RcptTo`). Once `CommitPending` is entered, the client cannot `RSET` away an in-flight handoff.

---

## 3. Envelope and MIME Separation

The proprietary SMTP contract strictly separates **SMTP envelope routing/control** from **immutable MIME payload content**, aligning with `Transport_Contract.md` and `MLR-0100` (`MimeComposer`).

### 3.1 Envelope Authority (`MAIL FROM` / `RCPT TO`)
- **Single-recipient transport boundary:** Consistent with `TransportSubmission` (`Mailer.Ports`) and `FakeTransportFixture`, each outbound SMTP transaction carries **one** `TransportRecipient` in `RCPT TO`. Batching multiple recipients into one `DATA` transaction is prohibited at this boundary so `250`/`4xx`/`5xx` outcomes map unambiguously to a single `AttemptId` and `RecipientId`.
- **Envelope sender (`MAIL FROM`):** Derived solely from the verified `SenderIdentityId` / route return-path configuration in the adapter/fixture. Client-supplied MIME `From:` or `Reply-To:` headers never alter `MAIL FROM`.
- **Address hygiene:** Envelope addresses must pass strict RFC 5321 mailbox validation. Source-routed paths (`@a,@b:user@c`), percent-hack routing (`user%target@relay`), whitespace, control characters, and bare `CR`/`LF` injection in command arguments are rejected (`501 5.5.4` / `553 5.1.3`).
- **Local fixture domain guard:** In local tests (`MLR-0064`, `MLR-0237`), only `.invalid` recipient domains are accepted; any non-`.invalid` domain fails closed before socket/stream write.

### 3.2 Immutable MIME Payload (`DATA`)
- **Pre-rendered immutable content:** `DATA` transmits the pre-rendered, hash-verified `RenderedMime` bytes (`TransportSubmission.ContentRef` / `ContentHash`) produced by core (`MimeComposer`). The SMTP session layer **must not** rewrite `Message-ID`, `From`, `To`, `Subject`, or body semantics (`MLR-0100` C14 invariant).
- **Header/envelope independence:** MIME `To:` / `Cc:` headers are informational payload headers only and **never** generate `RCPT TO` commands. `Bcc:` headers must not appear in rendered MIME.
- **Line-ending & dot-stuffing hygiene:**
  - All lines in `DATA` must use canonical `<CRLF>` (`\r\n`). Bare `\r` or bare `\n` is rejected before transmission (SMTP smuggling prevention).
  - Leading `.` on any payload line is dot-stuffed (`..`) on write and unstuffed on read; only an unstuffed `<CRLF>.<CRLF>` terminates `DATA`.
- **No unredacted secret or provider leakage:** Internal tenant IDs, credential references (`secretRef`), and database identifiers must not leak into `EHLO` greetings or unapproved headers; correlation tags use only whitelisted opaque `AttemptId` / `CorrelationId` metadata.

---

## 4. Durable Acceptance and Responsibility Transfer

An SMTP `250` response after `<CRLF>.<CRLF>` represents a **durable responsibility transfer** to the receiving MTA peer, not proof of end-user inbox delivery (`CORE_CONTRACT.md`, `Transport_Contract.md`).

- **Pre-250 commit requirement (server/fixture side):** A receiving MTA or fixture (`ScriptedSmtpFixture` / `PrivateSmtpSession`) must only emit `250 2.0.0 ...` after the envelope + MIME payload have been durably accepted into its spool/store. Any pre-commit failure returns `4xx` or `5xx` with zero durable state retained.
- **Post-250 client mapping (`SubmissionResult`):**
  - `250` after `<CRLF>.<CRLF>` maps to `SubmissionOutcome.AcceptedByTransport` with the peer's opaque queue/receipt token and phase evidence (e.g., `smtp_data_250`).
  - Once `AcceptedByTransport` is observed, the receiving MTA owns downstream delivery retries; Mailer core **must not** re-enqueue or failover that attempt.
- **Pre-handoff atomic attempt persistence:** Prior to opening or writing to the SMTP session, the worker persists the fenced attempt and immutable `RouteVersionId` (`Transport_Contract.md`). No database transaction is held open across SMTP network/stream I/O.

---

## 5. Retry Ambiguity and Protocol Limits

### 5.1 Failure Classification & Retry Ambiguity

Every protocol failure maps deterministically to `SubmissionOutcome`, separating proven pre-acceptance failures from ambiguous post-`DATA` outcomes:

| Protocol Phase | Observed Condition | Mapped `SubmissionOutcome` | Retry / Quarantine Rule |
|---|---|---|---|
| **Pre-`DATA` (connect, `EHLO`, `MAIL FROM`, `RCPT TO`, `354` wait)** | `4xx` reply (`421`, `450`, `451`, `452`) or connect/handshake timeout before `<CRLF>.<CRLF>` | `NotAcceptedTransient` | Proven pre-acceptance; eligible for core retry under attempt caps and `ExpiresAt`. |
| **Pre-`DATA` or `DATA` `5xx`** | `5xx` permanent rejection (`550`, `552`, `553`, `554`, policy/syntax/size reject) | `NotAcceptedPermanent` (or `PolicyBlocked` for explicit policy/suppression blocks) | Terminal for this attempt; never retried. |
| **During `DATA` body (before `<CRLF>.<CRLF>`)** | Socket close/timeout before terminating dot is transmitted | `NotAcceptedTransient` | Terminating `<CRLF>.<CRLF>` was never sent; peer cannot commit `250`. Safe to retry under caps/expiry. |
| **Post-`DATA` (`CommitPending`, after `<CRLF>.<CRLF>`)** | Socket EOF, RST, read timeout, malformed/truncated reply, or process crash before `250`/`4xx`/`5xx` is durably recorded | `Unknown` | **Ambiguous handoff:** quarantine attempt as `Unknown`. **Never** blindly retry or failover to another route. Unlock only if reconciliation (`ITransportReconciler`) returns `ReconcileResult.ProvenNotAccepted`. |
| **Post-`250` persistence loss** | Peer returned `250`, but worker crashes before persisting `AcceptedByTransport` | `Unknown` | Quarantined as `Unknown` on lease expiry; never resent blindly (`CORE_CONTRACT.md`). |

- **Adapter retry prohibition:** The SMTP session/adapter layer must **disable** automatic internal retries on any `CommitPending` failure (`Transport_Contract.md`).

### 5.2 Bounded Protocol Limits

All sessions enforce hard bounds to prevent resource exhaustion, unbounded buffering, and hung connections:

| Parameter | Bound / Limit | Enforcement & Reference |
|---|---|---|
| **Max recipients per session transaction** | `1` (`TransportRecipient`) | Single-recipient `TransportSubmission` contract (`ADR-001-TransportBoundary.md`, `MLR-0064`). |
| **Max composed MIME payload (`DATA`)** | `262,144` bytes (`256 KiB`) | Matches `IntakeLimits.DefaultMaxComposedMessageBytes`; enforced via `SIZE 262144` and streaming byte counter. |
| **Max command / reply line length** | `512` bytes (commands) / `512` bytes (reply lines, RFC 5321) | Reject/abort session immediately if exceeded without unbounded line buffering. |
| **Max multi-line reply lines** | `32` lines per SMTP reply | Prevents infinite `250-` / `451-` continuation loops. |
| **Max `NOOP` / `RSET` commands per session** | `8` control commands | Bounds idle/chatter loops within one session. |
| **Phase timeouts (connect, greeting, command, `DATA` commit)** | Configurable bounded timeouts (e.g., `5s` connect/command, `15s` `DATA` commit in fixtures; `CancellationToken` honored) | Timeout before `<CRLF>.<CRLF>` → `NotAcceptedTransient`; timeout in `CommitPending` → `Unknown`. |
| **Message expiry (`ExpiresAt`)** | Checked before session start (`CORE_CONTRACT.md`) | Expired attempts fail closed (`PolicyBlocked` / expired) without opening a session. |

---

## 6. In-Process and Private Loopback Test Harness (`MLR-0237`)

The downstream fixture implementation (`MLR-0237`) validates this contract using:
1. **In-process boundary (`PrivateSmtpSession.cs`):** Operates over in-memory/duplex `Stream` pairs or private loopback sockets with deterministic clocks/timeouts and zero external network dependencies.
2. **Private loopback server (`ScriptedSmtpFixture.cs`, `MLR-0099`):** Binds strictly to `IPAddress.Loopback` (`127.0.0.1`) on ephemeral port `0`, driving scripted `220`/`250`/`4xx`/`5xx` replies and forced mid-`DATA` or post-`DATA` disconnects.
3. **Required verification scenarios (`MtaProtocolTests.cs`):**
   - Happy path `220` → `EHLO` → `MAIL FROM` → `RCPT TO` → `DATA` → `354` → `<CRLF>.<CRLF>` → `250` → `AcceptedByTransport` with opaque receipt.
   - Out-of-order command rejection (`503 5.5.1`) and non-`.invalid` domain rejection.
   - Envelope vs. MIME separation: `RCPT TO` single-recipient enforcement, `MimeComposer` `Message-ID` preservation, bare `CR`/`LF` rejection, and `256 KiB` size bound.
   - Pre-`DATA` `4xx` → `NotAcceptedTransient` (retry-eligible) vs. `5xx` → `NotAcceptedPermanent`.
   - Forced disconnect/timeout *before* `<CRLF>.<CRLF>` → `NotAcceptedTransient` vs. *after* `<CRLF>.<CRLF>` (`CommitPending`) → `Unknown` quarantine (never auto-retried).

---

## 7. Open Later Qualification Prerequisites

The following operational, DNS, egress, and TLS prerequisites are **explicitly open** and deferred to later gated qualification stories; local fixture tests do **not** satisfy or waive them:

1. **Public DNS / MX Resolution:** Authoritative MX lookup, A/AAAA fallback, DNSSEC/DANE considerations, negative-caching behavior, and private-IP/SSRF egress filtering on resolved MX hosts.
2. **Egress & IP Reputation:** Dedicated outbound static IPs, rDNS/PTR alignment, SPF (`v=spf1`), DKIM signing key management/rotation, DMARC alignment, and ISP feedback-loop (FBL) / warm-up schedules.
3. **Production TLS & MTA Operations:** Opportunistic vs. strict MTA-STS / DANE TLS negotiation, cipher-suite policy, certificate validation policy for remote MXs, connection pooling/concurrency per destination MX, tarpit/rate-limit adaptation, and spool durability/monitoring.
4. **Governance & Activation Gates:** Explicit owner approvals (`G6_DECISION`, `EXTERNAL_ACTIVATION`, `PROPRIETARY_FEASIBILITY`, `G7A_SIGNOFF`) before any proprietary MTA code is registered in `Mailer.Worker` or permitted to open non-loopback sockets.

---

## 8. Verification & Evidence Record

- **Scope:** Only `autopilot/projects/mailer/backend/architecture/ProprietaryMtaProtocol.md` (design specification; no runtime code, `Program.cs` registration, or deployment wiring modified).
- **Inspected source, decision, and receipt references:**
  - `autopilot/projects/mailer/agent-packages/gated/mlr-0236.md`
  - `autopilot/projects/mailer/governance/decisions/local-parallel-backlog.json` (`MAILER_LOCAL_PARALLEL_BACKLOG`, `MLR-0236`, `MLR-0237`)
  - `autopilot/projects/mailer/docs/CORE_CONTRACT.md` & `autopilot/projects/mailer/docs/Transport_Contract.md`
  - `autopilot/projects/mailer/backend/architecture/ADR-001-TransportBoundary.md`, `PrivateSmtpSubmission.md`, `PublicSmtpSubmission.md`
  - `services/mailer/tests/Mailer.Tests/Fixtures/FakeTransportFixture.cs` (`MLR-0064` receipt `89cfcc48d2a8a9a0c22484864ebbf1daa6077b67`)
  - `services/mailer/tests/Mailer.Tests/Fixtures/ScriptedSmtpFixture.cs` (`MLR-0099`)
  - `MLR-0100` receipt (`49c76d1741acf3da76252a94ba4cfdb80b60b65c`)
- **Verification checks:** `git diff --check` and redacted staged secret scan (`gitleaks`) run on the scoped commit; exact file inspected against all acceptance criteria.
- **Untested conditions:** No live SMTP connection, public DNS/MX lookup, outbound internet egress, TLS handshake with external MXs, or runtime worker registration was executed (`MAILER_LOCAL_PARALLEL_BACKLOG` fixture-only boundary).
