# Open-Source MTA Documented Capability Comparison (MLR-0313)

| Field | Value |
|---|---|
| Story | `MLR-0313` — Compare documented Postal, Postfix and Haraka capabilities |
| Gate | `MAILER_LOCAL_PARALLEL_BACKLOG` ([local-parallel-backlog.json](../../governance/decisions/local-parallel-backlog.json)) |
| Scope | `autopilot/projects/mailer/backend/architecture/OpenSourceMtaFixtureComparison.md` (only) |
| Hard dependency | `MLR-0100` (`Done`, [FeedbackConformanceTests.cs](../../../../services/mailer/tests/Mailer.Tests/FeedbackConformanceTests.cs)) |
| Companion for | `MLR-0222` ([mlr-0222.md](../../agent-packages/gated/mlr-0222.md), held under `G4_SIGNOFF; SELFHOST_LAB`) |
| Related contracts | [CORE_CONTRACT.md](../../docs/CORE_CONTRACT.md), [Transport_Contract.md](../../docs/Transport_Contract.md), [ADR-001-TransportBoundary.md](./ADR-001-TransportBoundary.md) |
| Baseline | `feature/mailer-core` |

This document is a **local preparation artifact** for `MLR-0222`. It compares **Postal**, **Postfix**, and **Haraka** using pinned documented releases, public documentation, and Mailer's existing neutral transport/feedback contracts. It does **not** install any MTA service, execute live network/SMTP traffic against external MTAs, claim measured throughput/latency/deliverability performance, or select a production candidate.

---

## 1. Boundaries, Non-Claims, and Observations vs. Assumptions

1. **No service installation or live execution:** No Postal, Postfix, or Haraka binaries, containers, databases, or daemons were installed or started in this local lane. All MTA-specific rows in Section 3 are **documented capabilities** from public upstream references, not locally measured runtime observations.
2. **No production candidate selected:** Choosing an open-source MTA (or choosing self-hosting vs. managed relay) requires `MLR-0220` (`SelfHostEconomicGate.md`), `MLR-0222` (`OpenSourceMtaComparison.md`), and explicit human/governance sign-off (`G4_SIGNOFF; SELFHOST_LAB`).
3. **No measured performance claims:** Throughput, queue drain rate, CPU/RAM/IOPS footprint, TLS handshake overhead, and ISP acceptance/deferral rates are **unknown** until an isolated lab executes the validation matrix in Section 5.
4. **Observations vs. scenario assumptions separated:**
   - **Observed in this repository:** Mailer's neutral port contracts (`IEmailTransport`, `ITransportCapabilities`, `ITransportEventNormalizer`, `ITransportReconciler`, `IDispatchQueue`), `SubmissionOutcome` / `SubmissionResult`, `TransportCapabilityDecision`, `ReconciliationPolicy`, `EventLedger` / `StatusProjector` conformance (`MLR-0100` / `FeedbackConformanceTests.cs`), and loopback `SmtpFixtureTests` behavior.
   - **Documented upstream references (unexecuted locally):** Pinned version tags, licenses, SMTP/HTTP submission surfaces, DSN/webhook models, TLS modes, and spool/recovery mechanics of Postal, Postfix, and Haraka.
   - **Lab scenario assumptions:** Synthetic `.invalid` recipient/domain fixtures, loopback or isolated private-subnet lab topology, and mock/sink destination MXs used to define the reproducible validation matrix in Section 5.

---

## 2. Traceability to Repository Inputs and Documented References

| Artifact / Concept | Repository Input or Public Reference | Verified Role / Relevance |
|---|---|---|
| Transport boundary & layer isolation | [ADR-001-TransportBoundary.md](./ADR-001-TransportBoundary.md) (`MLR-0025`) | Keeps Postal/SMTP/SES SDKs, credentials, and vendor types out of `Mailer.Contracts`, `Mailer.Domain`, `Mailer.Application`, `Mailer.Ports`, and `Mailer.Infrastructure`. |
| Neutral submission & outcome invariants | [SubmissionResult.cs](../../../../services/mailer/src/Mailer.Ports/SubmissionResult.cs) | Defines exact 5-value `SubmissionOutcome` (`AcceptedByTransport`, `NotAcceptedTransient`, `NotAcceptedPermanent`, `PolicyBlocked`, `Unknown`), opaque `TransportReceiptId` (only on `AcceptedByTransport`), and redacted `ProviderDiagnostic`. |
| Deny-by-default capabilities | [TransportCapabilities.cs](../../../../services/mailer/src/Mailer.Ports/TransportCapabilities.cs) | `TransportCapabilityDecision.CanSubmit` / `CanUse` treats `Unsupported`, `Unknown`, and undeclared capability names as deny-by-default (`false`). |
| Ambiguous handoff reconciliation | [ReconcileResult.cs](../../../../services/mailer/src/Mailer.Ports/ReconcileResult.cs) | `ReconciliationPolicy.Decide` allows retry (`AllowRetry`) **only** for `ReconciledNotAcceptedTransient` with `ResendAuthorized == true`; `StillUnknown` -> `QuarantineUnknown`; `Unmatched` -> `EscalateForReview`. |
| Feedback & ledger conformance (`MLR-0100`) | [FeedbackConformanceTests.cs](../../../../services/mailer/tests/Mailer.Tests/FeedbackConformanceTests.cs) | Verifies replay idempotency (`EventLedger`), provenance (`ServerObserved` vs. `TransportRemote`), unmatched/forged quarantine, route migration preservation, late bounce/complaint suppression, and backup/restore reconciliation. |
| Core & transport invariants | [CORE_CONTRACT.md](../../docs/CORE_CONTRACT.md), [Transport_Contract.md](../../docs/Transport_Contract.md) | Establishes at-least-once worker dispatch, fenced leases, immutable `RouteVersionId`, `Unknown` quarantine on ambiguous handoff, and `SMTP 250` = peer responsibility transfer (not inbox). |
| Gated downstream scope | [mlr-0222.md](../../agent-packages/gated/mlr-0222.md), [mlr-0220.md](../../agent-packages/gated/mlr-0220.md) | `MLR-0222` (`OpenSourceMtaComparison.md`) requires `MLR-0220` + `MLR-0100` `Done` and `G4_SIGNOFF; SELFHOST_LAB`. |
| Upstream MTA documentation | Postal (`postalserver/postal` `v3.5.0`), Postfix (`3.11.8`), Haraka (`haraka/Haraka` `v3.4.0` / `v4.0.0-alpha`) | Source of pinned documented versions, licenses, and protocol/spool/feedback capabilities compared in Section 3. |

---

## 3. Pinned Documented Comparison: Postal vs. Postfix vs. Haraka

All MTA capabilities below are **documented** behaviors for the pinned releases; none were executed against live MTA processes in `MLR-0313`.

| Dimension | Postal (`postalserver/postal`) | Postfix | Haraka (`haraka/Haraka`) | Mailer Contract Alignment (`Mailer.Ports` / `CORE_CONTRACT.md`) |
|---|---|---|---|---|
| **Pinned Documented Version** | `v3.5.0` (GitHub release) | `3.11.8` (3.11.x stable series) | `v3.4.0` stable (`v4.0.0-alpha` TypeScript rewrite in development on `v4` branch) | Adapter-owned via `TransportKey` / `InstanceId`; core remains version-agnostic. |
| **License** | **MIT License** | **Dual-licensed: IBM Public License (IPL) 1.0 or Eclipse Public License (EPL) 2.0** | **MIT License** | All three are OSI-approved open-source licenses; legal/license review for distribution/ops remains an owner decision. |
| **Architecture & Runtime Dependencies** | Ruby/Rails + MariaDB/MySQL + RabbitMQ/worker processes; opinionated all-in-one delivery platform. | C modular multi-process daemon (`master`, `smtpd`, `cleanup`, `qmgr`, `smtp`, `bounce`); local filesystem spool (`incoming`, `active`, `deferred`). | Node.js event-driven plugin-based SMTP server (`plugins/` lifecycle hooks for connect, rcpt, data, queue, outbound). | Must sit behind `IEmailTransport` adapter; DB/spool/plugin internals must never leak into `Mailer.Domain` or `Mailer.Application`. |
| **SMTP / API Acceptance** | Both **HTTP API** (`/api/v1/send/message`, `/api/v1/send/raw`) and **SMTP** submission (`AUTH` / IP ACL). | **SMTP / LMTP / `sendmail` CLI** only; no native HTTP send API. | **SMTP** natively; HTTP submission only if a custom/community plugin is added (not core). | Mailer Worker submits **one recipient** per `TransportSubmission` (`Transport_Contract.md`). HTTP API (Postal) vs. SMTP `250 OK` (Postfix/Haraka) both map to `SubmissionOutcome.AcceptedByTransport` only on confirmed receipt. |
| **MIME Handling & Limits** | Accepts structured JSON fields (rendered by Postal) or raw RFC 5322 MIME (`/api/v1/send/raw`); enforces server-configured message size limits. | Full RFC 5321/5322/2045/6532 (SMTPUTF8) MIME processing via `cleanup(8)`; configurable `message_size_limit`, header checks, and `8BITMIME` / `SMTPUTF8` negotiation. | Parses and streams RFC 5322 MIME through JS/TS plugin pipeline (`transaction.message_stream`); supports `8BITMIME`, `SMTPUTF8` (via plugins/config), and `databytes` size limits. | Mailer core (`SafeTemplateRenderer` / MIME composer) constructs bounded safe MIME (`256 KiB` composed limit in `IntakeLimits`) before calling `IEmailTransport`; raw public MIME is isolated from HTTP v1. |
| **Feedback & Event Model** | Native **signed HTTP webhooks** (`MessageSent`, `MessageDelayed`, `MessageDeliveryFailed`, `MessageBounced`, `MessageHeld`, `MessageLinkClicked`, etc.) + message inspection API. | No native HTTP webhooks; emits **syslog/maillog** structured status lines (`status=sent/deferred/bounced`) and **RFC 3464 DSNs** to envelope `MAIL FROM` / VERP. | No built-in webhook server by default; emits structured logs and exposes **outbound delivery/bounce hooks** (`delivered`, `deferred`, `bounce`) for custom webhook/queue plugins. | `ITransportEventNormalizer` requires trusted ingress verification (`VerifiedTransportEvent`) + `DeliveryProvenanceClass.TransportRemote`. Syslog/DSN-only MTAs require a verified adapter/collector bridge before entering `EventLedger`. |
| **DSN (RFC 3464) & Bounce Correlation** | Generates/parses bounces and correlates via Postal message ID / token / Return-Path; surfaces structured bounce events via webhook/UI. | Native RFC 3464 DSN generation (`bounce(8)`) and VERP support (`recipient_delimiter`); remote DSNs arrive at envelope sender (`MAIL FROM`) and require VERP/header correlation. | Supports outbound bounce/DSN generation (`outbound/bounce`) and custom `MAIL FROM` / VERP correlation in plugins; remote DSNs require inbound listener + correlation logic. | `CORE_CONTRACT.md` & `MLR-0100`: SMTP DSNs may be absent or forged; unmatched/forged DSNs must be quarantined in `EventLedger`, never trusted blindly to mutate prior facts. |
| **TLS & Transport Security** | Supports TLS for SMTP inbound/outbound (`STARTTLS` / opportunistic or policy-configured) and HTTPS for API/webhooks; exact MTA-STS/DANE support depends on configuration/proxy. | Mature `STARTTLS` + implicit TLS (`smtps`), configurable TLS policy maps (`may`, `encrypt`, `verify`, `secure`), and native **DANE** (`dane`, `dane-only`) with DNSSEC resolver; MTA-STS via policy daemon (`postfix-mta-sts-resolver`). | Supports `STARTTLS` (inbound/outbound via `tls` plugin & `outbound.ini`), SNI/cert config, and outbound TLS verification options; MTA-STS/DANE require external plugins or resolvers. | `TransportCapabilities` must explicitly declare TLS/verification capabilities (`Supported` vs. `Unsupported` vs. `Unknown`); `TransportCapabilityDecision` denies by default if undeclared. |
| **Capabilities & Feature Gaps vs. `Mailer.Ports`** | Rich HTTP API + webhooks + message status query (`ITransportReconciler` candidate), but adds MariaDB + RabbitMQ operational state outside Mailer's Postgres ledger. | Battle-tested SMTP/DSN/TLS/DANE engine and local disk queue, but lacks native HTTP API, native signed webhooks, and post-handoff HTTP query API (`ReconcileAsync` requires spool/log bridge). | Lightweight programmable Node.js SMTP pipeline (easy custom `X-Mailer-*` header correlation or webhook plugin), but lacks Postal's built-in persistence/UI and Postfix's mature C spool/DANE ecosystem. | `ITransportCapabilities` surfaces gaps explicitly; `ITransportReconciler` returns `NotSupported` or `Inconclusive` if an adapter cannot prove `ProvenNotAccepted`. |
| **Recovery, Spooling & Ambiguous Handoffs** | MariaDB + RabbitMQ persistence; crash during `/api/v1/send/*` or SMTP handoff requires querying Postal message state or quarantining as `Unknown`. | Crash-safe atomic spool files (`fsync` queue files) survive daemon restart; however, crash between Mailer's SMTP `DATA .` and Mailer persisting `AcceptedByTransport` leaves Mailer in `Unknown` unless correlated via queue ID/message ID. | Outbound queue directory (`queue/`) on disk with per-recipient retry files; crash during SMTP `DATA .` or plugin hook leaves Mailer in `Unknown` without durable receipt correlation. | `CORE_CONTRACT.md` & `ReconciliationPolicy`: ambiguous post-handoff timeouts/crashes **must** become `SubmissionOutcome.Unknown` and quarantine (`QuarantineUnknown`); **never** blind-resend on timeout or route switch. |

---

## 4. Mapping to Mailer Adapter & Core Invariants

Regardless of which candidate is later evaluated in `MLR-0222`, any future adapter under `services/mailer/src/` must satisfy all of the following invariants verified in `ADR-001-TransportBoundary.md`, `Transport_Contract.md`, and `MLR-0100`:

1. **Single-Recipient Boundary:** `IEmailTransport.SubmitAsync(TransportSubmission, CancellationToken)` submits **one** recipient per call. Multi-recipient fan-out and `RouteVersionId` selection remain in `Mailer.Application`.
2. **Strict Outcome Mapping:**
   - Confirmed HTTP `200`/`201`/`202` (Postal API) or SMTP `250 2.0.0` (Postfix/Haraka) -> `SubmissionOutcome.AcceptedByTransport` with non-empty opaque `TransportReceiptId`.
   - Proven pre-acceptance `4xx` / transient socket connect failure (before `DATA` / API submit) -> `SubmissionOutcome.NotAcceptedTransient` (with optional `RetryAfter`).
   - Proven `5xx` rejection -> `SubmissionOutcome.NotAcceptedPermanent`.
   - Timeout, connection reset, or worker crash **after** `DATA .` or HTTP request transmission -> `SubmissionOutcome.Unknown` (receipt-free, quarantined; **adapter automatic retries disabled**).
3. **Provenance & Replay Safety (`MLR-0100`):**
   - `EventLedger` deduplicates by trusted `(SourceNamespace, SourceEventId)` and preserves earlier `ServerObserved` facts alongside later `TransportRemote` facts.
   - Forged or unmatched webhooks/DSNs are quarantined (`Quarantined = true`), never projected as valid delivery state.
   - Late `Bounce` / `Complaint` updates suppression for future sends without erasing prior `AcceptedByTransport` or `RemoteAccepted` facts.
4. **Deny-by-Default Capabilities:** `TransportCapabilities` must explicitly mark unsupported features (e.g., if Postfix/Haraka has no native `ReconcileAsync` query API, declare `NotSupported` rather than guessing `ProvenNotAccepted`).

---

## 5. Reproducible Validation Matrix (For Future Isolated Lab `MLR-0222`)

The following matrix defines deterministic, reproducible test scenarios for a **future** sponsor-approved isolated lab (`G4_SIGNOFF; SELFHOST_LAB`). All scenarios use synthetic `.invalid` addresses/domains and an isolated loopback or private-lab sink MX—never real recipients or public egress.

| Test ID | Capability Area | Scenario & Deterministic Stimulus | Expected Observable Assertion | Mailer Contract / `MLR-0100` Mapping |
|---|---|---|---|---|
| **LAB-01** | **MIME & Size Bounds** | Submit bounded `text/plain` + `text/html` MIME (`<= 256 KiB`), `SMTPUTF8` recipient local-part/domain (`.invalid`), and oversized payload (`> 256 KiB`). | Valid bounded MIME accepted with intact headers/body at sink MX; oversized payload rejected pre-handoff (`NotAcceptedPermanent` / `PolicyBlocked`) without partial send. | `IntakeLimits` (`256 KiB`), `TransportCapabilities` size/UTF-8 flags. |
| **LAB-02** | **SMTP vs. API Acceptance** | Submit 1-recipient `TransportSubmission` with deterministic correlation tag (`AttemptId`/`MessageId`) via Postal HTTP API vs. Postfix/Haraka SMTP `AUTH` + `STARTTLS`. | `AcceptedByTransport` returned **only** after durable `250 2.0.0` or HTTP `2xx` with opaque `TransportReceiptId`; no receipt on `4xx`/`5xx`. | `SubmissionResult.Invariants.Validate`, `Transport_Contract.md`. |
| **LAB-03** | **Ambiguous Handoff & Recovery** | Inject TCP reset / timeout immediately after SMTP `DATA .` (or HTTP POST body flush) before client reads response; restart MTA mid-spool. | Mailer records `SubmissionOutcome.Unknown` (no `TransportReceiptId`, no automatic retry); MTA spool either drains once or reconciles cleanly without duplicate delivery. | `ReconciliationPolicy.Decide` -> `QuarantineUnknown`; `CORE_CONTRACT.md`. |
| **LAB-04** | **Feedback & DSN Correlation** | Trigger sink MX `250` (remote accept), `451` (deferral), `550 5.1.1` (hard bounce), and an unauthenticated/forged webhook or DSN with mismatched attempt tag. | Authenticated events normalize to `DeliveryProvenanceClass.TransportRemote`; duplicate webhook/DSN replay is idempotent; forged/unmatched event is quarantined in `EventLedger`. | `MLR-0100` `C08` (replay), `C09` (foreign/forged), `C16` (late bounce). |
| **LAB-05** | **TLS Enforcement** | Connect to sink MX with: (a) valid TLS cert, (b) expired/self-signed cert under `verify`/`secure` policy, (c) downgraded/stripped `STARTTLS`. | Policy-enforced TLS rejects (b) and (c) deterministically as `NotAcceptedTransient` or `PolicyBlocked` per config; never silently falls back to cleartext when TLS is required. | `TransportCapabilities` TLS policy declaration; fail-closed posture. |
| **LAB-06** | **Queue Spool & `ExpiresAt` Expiry** | Defer sink MX (`451`) past `TransportSubmission.ExpiresAt`; inspect MTA spool & Mailer admission gate. | Expired unhanded-off attempts fail closed before network call (`PolicyBlocked`); already-handed-off attempts do not duplicate on route pause/failback. | `CORE_CONTRACT.md`, `MLR-0100` `C10` (route migration). |
| **LAB-07** | **Capability & Reconcile Honesty** | Query `ITransportCapabilities.Describe` and `ITransportReconciler.ReconcileAsync` for an `Unknown` attempt on each candidate. | Capabilities accurately report `Supported` / `Unsupported` / `Unknown`; `ReconcileAsync` returns `ProvenNotAccepted` **only** with positive proof, otherwise `Inconclusive` / `NotSupported`. | `TransportCapabilityDecision`, `ReconciliationPolicy`. |

---

## 6. Unknowns and Missing Evidence (Required Before `MLR-0222` Selection)

The following items cannot be determined from public documentation or local fake/loopback fixtures and remain **missing evidence** for `MLR-0220` / `MLR-0222`:

1. **Runtime Spool & Crash Recovery Under Load:** Actual disk IOPS, `fsync` latency, and duplicate-delivery behavior of Postal (MariaDB + RabbitMQ), Postfix (`qmgr` file spool), and Haraka (Node.js disk queue) under sudden `SIGKILL` during active `DATA .` handoffs.
2. **Webhook / DSN Collector Fidelity:** End-to-end latency and failure modes of bridging Postfix syslog/RFC 3464 DSNs or custom Haraka plugins into `ITransportEventNormalizer`, compared with Postal's built-in webhook delivery and retry queue.
3. **TLS / DANE / MTA-STS Interoperability:** Real-world DNSSEC/DANE and MTA-STS policy behavior across target MXs, and certificate rotation ergonomics under zero-downtime reload.
4. **Operational & Staffing Fit (`MLR-0220` Dependency):** Measured SRE/ops hours for Ruby/MariaDB/RabbitMQ (Postal) vs. C/config/log-bridge (Postfix) vs. Node.js/custom-plugin maintenance (Haraka), plus security patching cadence.
5. **License & Supply-Chain Sign-Off:** Legal/owner confirmation of MIT (Postal, Haraka) vs. IPL 1.0 / EPL 2.0 (Postfix) and container/OS package pinning for the target deployment environment.

---

## 7. Verification and Evidence Record (`MLR-0313`)

- **Scope:** Only `autopilot/projects/mailer/backend/architecture/OpenSourceMtaFixtureComparison.md` (no application code, runtime registration, `Program.cs` wiring, or deployment config modified).
- **Repository Inputs Inspected:**
  - `autopilot/projects/mailer/docs/CORE_CONTRACT.md`
  - `autopilot/projects/mailer/docs/Transport_Contract.md`
  - `autopilot/projects/mailer/backend/architecture/ADR-001-TransportBoundary.md`
  - `autopilot/projects/mailer/agent-packages/gated/mlr-0220.md` and `mlr-0222.md`
  - `services/mailer/src/Mailer.Ports/SubmissionResult.cs`, `TransportCapabilities.cs`, `ReconcileResult.cs`
  - `services/mailer/tests/Mailer.Tests/FeedbackConformanceTests.cs` (`MLR-0100`, `Done`)
- **Verification Commands Run:**
  - `dotnet --list-sdks`, `python -B "C:/Projects/Mailer-Runner-0269/autopilot/mailer_external.py" check --deep`, `git diff --check`, and redacted staged secret scan (`gitleaks.exe protect --staged --no-banner --redact`) executed prior to commit (exact outputs recorded in the native submission receipt).
- **Untested Conditions:**
  - No Postal, Postfix, or Haraka services were installed or executed.
  - No live SMTP/HTTP traffic, DNS/PTR queries, TLS handshakes against external MXs, or performance benchmarks were run.
