# Wire-Level Compatibility Research: Documented SendGrid v3 Subset vs. Mailer

- **Story:** `MLR-0245` — Assess a documented SendGrid compatibility subset locally
- **Gate:** `MAILER_LOCAL_EXTERNAL_BASELINE` (`autopilot/projects/mailer/governance/decisions/remaining-backlog-evidence-baseline.json`)
- **Predecessors:**
  - `MLR-0216` (`autopilot/projects/mailer/backend/docs/ProviderMigrationGuide.md`, commit `cade4c599823346e772d6aa4399aa2ef3e9d561d`)
  - `MLR-0094` (`services/mailer/clients/typescript/src/client.ts`, `services/mailer/clients/typescript/test/client.test.ts`, commit `e0216639180bc0645934b164bf34bdcb615a77af`)
- **Status:** Local wire-level assessment only. **No SendGrid compatibility alias or API is published or implemented.**

---

## 1. Scope Boundary and Non-Claims

1. **No alias or compatibility API published:** This document extends `ProviderMigrationGuide.md` (`MLR-0216`) with a wire-level comparison against the documented SendGrid Web API v3 contract. It does not implement, expose, or publish a SendGrid-compatible endpoint or SDK wrapper.
2. **No parity inferred from fixture coverage:** Existing `.NET` (`services/mailer/tests/Mailer.Tests/`), `TypeScript` (`services/mailer/clients/typescript/test/client.test.ts`), and loopback SMTP fixture tests verify Mailer's own contracts under synthetic `.invalid` fixtures and fake/mocked delivery. They do **not** prove wire parity with live SendGrid endpoints.
3. **Documented vendor contracts only:** SendGrid v3 behavior is cited from public SendGrid Web API v3 documentation; no live SendGrid account, credential, or network call was executed.
4. **Open release and owner decisions:** Any future SendGrid compatibility adapter, beta entry, or public API alias requires separate owner approval and dedicated implementation and contract-test stories.

---

## 2. Documented Endpoints Cited

### 2.1 SendGrid Web API v3 (Documented Public Contract, Not Executed Live)

| Endpoint / Surface | Auth & Headers | Purpose in Documented Contract |
|---|---|---|
| `POST /v3/mail/send` | `Authorization: Bearer <SG_KEY>`, optional `On-Behalf-Of: <subuser>` | Submit one message with `personalizations[]` (up to `1,000` recipients/personalizations), `from`, `subject`, `content[]`, `attachments[]`, `template_id`, `dynamic_template_data`, `headers`, `custom_args`, `send_at`, `batch_id`, `tracking_settings`, `mail_settings`. Returns `202 Accepted` with `X-Message-Id` header. |
| `POST /v3/mail/batch` | `Authorization: Bearer <SG_KEY>` | Generate a `batch_id` for grouping scheduled sends (`send_at`) so they can be paused or canceled via `/v3/user/scheduled_sends`. |
| `GET /v3/messages/{msg_id}` | `Authorization: Bearer <SG_KEY>` | Email Activity API lookup (separate paid add-on; not enabled on all SendGrid tiers). |
| Event Webhook (`POST` to caller URL) | Signed webhook (`X-Twilio-Email-Event-Signature`, `X-Twilio-Email-Event-Signature-Timestamp`) | Pushes `processed`, `dropped`, `delivered`, `deferred`, `bounce`, `spamreport`, `unsubscribe`, `open`, `click` events. |

### 2.2 Mailer HTTP v1 and Authenticated SMTP (Verified in Pinned Source)

| Endpoint / Surface | Source of Truth | Auth & Request/Response Contract |
|---|---|---|
| `POST /v1/messages` | `services/mailer/src/Mailer.Api/Endpoints/MessageIntakeEndpoints.cs` | Requires `X-Api-Key` (server-derived `TenantId`, `AppId`, `StreamId`) and single-value `Idempotency-Key`. Accepts `MessageIntakeDto` (`senderIdentityId`, `recipients` max `10`, `templateId`, `templateVersion`, optional `variables`, `expiresAt`, `correlationId`). Returns `202 Accepted` (`MessageAcceptedDto`: `messageId`, `status: "queued"`, `recipientIds`, `acceptedAt`). |
| `POST /v1/messages/batch` | `services/mailer/src/Mailer.Api/Endpoints/BatchEndpoints.cs`, `BatchIntakeService.cs`, `BatchContracts.cs` | Requires `X-Api-Key`. Accepts `BatchMessageIntakeDto` (`items`: up to `100` `BatchMessageItemDto` entries with `itemKey` max `128` chars and `message: MessageIntakeDto`; max `512 KiB` raw UTF-8 body). Returns `202 Accepted` (`BatchMessageResultDto`) with per-item `accepted`/`rejected` outcomes. |
| `GET /v1/messages/{messageId}` | `services/mailer/src/Mailer.Api/Endpoints/MessageStatusEndpoints.cs` | Requires `X-Api-Key`. Returns `200 OK` (`MessageStatusResponse`) with scoped per-recipient status (`queued`, `leased`, `accepted_by_transport`, `not_accepted_transient`, `not_accepted_permanent`, `policy_blocked`, `unknown`) and no provider IDs. Returns `404` for both missing and foreign-scope IDs. |
| Authenticated SMTP Submission | `services/mailer/src/Mailer.Infrastructure/PublicSmtpSubmissionHandler.cs`, `PublicSmtpSubmission.md` | Separate RFC 5321/5322 MIME boundary (`STARTTLS`/implicit TLS + `AUTH PLAIN`/`LOGIN`, `256 KiB` composed limit, max `10` `RCPT TO`). Verified in local loopback fixture (`PublicBindEnabled = false`); staging compatibility remains in `MLR-0213`. |

---

## 3. Wire-Level Classification: SendGrid v3 vs. Mailer

| Dimension | SendGrid v3 (`POST /v3/mail/send`) | Mailer (`POST /v1/messages`, `POST /v1/messages/batch`) | Compatibility Classification |
|---|---|---|---|
| **MIME & Content** | Inline `content: [{ type, value }]` (`text/plain`, `text/html`, custom MIME), arbitrary `headers`, base64 `attachments[]`, raw MIME not used on `/v3/mail/send`. | **Template-only JSON intake.** `IntakeLimits.Default` enforces `64 KiB` (`65,536` bytes) JSON body and `256 KiB` (`262,144` bytes) composed message (`IntakeLimits.cs`). No inline `content[]`, no `attachments[]`, no arbitrary MIME `headers`. Raw RFC 5322 MIME is isolated to `PublicSmtpSubmissionHandler`. | **Incompatible on HTTP v1.** Only pre-approved templates (`text/plain` + `text/html` rendered by `SafeTemplateRenderer`) are supported. |
| **Templates** | `template_id` (string); defaults to active version if unpinned; `dynamic_template_data` supports arbitrary nested JSON objects/arrays and Handlebars logic/conditionals/loops including unescaped `{{{var}}}`. | Mandatory `templateId` + explicit immutable integer `templateVersion`; `variables` is a flat `Record<string, string>` (`Dictionary<string, string>`). `SafeTemplateRenderer` performs single-pass `{{var}}` substitution only (no loops, conditionals, or nested objects; strict placeholder name rules). | **Strict subset only.** Compatible only when SendGrid templates are migrated to version-pinned Mailer templates using flat string variables. |
| **Batch & Personalization** | Up to `1,000` `personalizations[]` per `POST /v3/mail/send` call, each with independent `to`/`cc`/`bcc`, `dynamic_template_data`, `substitutions`, `custom_args`, `send_at`; all-or-nothing `202` or `4xx`. | `POST /v1/messages` caps at `10` recipients (`IntakeLimits.DefaultMaxRecipients`) sharing one `templateId`, `templateVersion`, and `variables` map (no `cc`/`bcc`). `POST /v1/messages/batch` caps at `100` items (`BatchLimits.DefaultMaxItems`), `128`-char `itemKey`, `512 KiB` (`524,288` bytes) raw body, with **partial validation** (`202` with `acceptedCount`/`rejectedCount`). | **Partial / reshaped.** Multi-personalization SendGrid requests must be split into `POST /v1/messages/batch` items (≤ 100 items, ≤ 512 KiB) with caller-assigned `itemKey`s. |
| **Idempotency** | **None natively.** Retrying `POST /v3/mail/send` after timeout or `5xx` can create duplicate sends. | **Mandatory.** `POST /v1/messages` requires single non-empty `Idempotency-Key` header (`24h` `KeyRetention` scoped to `(TenantId, AppId, StreamId)` + canonical request hash): identical replay -> `202` with original `messageId`/`recipientIds`; payload mismatch -> `409` (`urn:mailer:problem:idempotency-conflict`). `POST /v1/messages/batch` deduplicates per item via `itemKey` across reordered retries (`BatchIntakeService.cs`). | **Mailer stricter (superset).** Any SendGrid-to-Mailer migration must synthesize deterministic `Idempotency-Key` / `itemKey` values before first send and reuse them on retry. |
| **Error Semantics** | JSON `{ "errors": [{ "message", "field", "help" }] }` with `400`, `401`, `403`, `413`, `429`, `5xx`. | RFC 9457 `application/problem+json` (`ApiProblem.ProblemDetails`: `type`, `title`, `status`, `detail`, `instance`, `timestamp`, optional `errors`). Uses `400` (`invalid-request`, `recipient-limit-exceeded`, `expired-request`, `expiry-too-long`), `401` (`unauthenticated`), `403` (`forbidden-sender`), `404` (`not-found`), `409` (`idempotency-conflict`), `413` (`payload-too-large`, `composed-message-too-large`), `429` (`rate-limited`), `503` (`precommit-unavailable`). Batch returns `202` with per-item `{ code, message, field }` for item rejections, or `ApiProblem` for envelope/`503` failures. | **Incompatible wire shape.** Callers and SDKs (`MailerClient.cs`, `client.ts`) must parse RFC 9457 `ProblemDetails` and batch `BatchItemOutcomeDto`, not SendGrid `errors[]`. |
| **Rate-Limit Semantics** | `429 Too Many Requests` with `X-RateLimit-Limit`, `X-RateLimit-Remaining`, `X-RateLimit-Reset` headers (rolling window). | Atomic per-stream `(TenantId, AppId, StreamId)` quota reservation (`QuotaPolicy.cs`) before commit; returns `429` (`urn:mailer:problem:rate-limited`) with mandatory `Retry-After` header (`IntakeLimits.DefaultQuotaRetryAfterSeconds = 30`). Also sets `Retry-After` (default `5`s) on retryable `503` (`MessageIntakeEndpoints.cs`, `BatchEndpoints.cs`). No `X-RateLimit-*` headers are emitted. | **Different header & window model.** Callers must honor `Retry-After` (`MailerApiError.retryAfterSeconds`) rather than `X-RateLimit-Reset`. |

---

## 4. Key Wire Differences and Sanitization Hazards

1. **Template Injection, XSS, and URI-Scheme Smuggling:**
   - *SendGrid:* Triple-stash Handlebars (`{{{url}}}`) or unescaped HTML variables allow raw HTML/script injection if caller inputs are untrusted.
   - *Mailer (`SafeTemplateRenderer.cs`):* Enforces single-pass substitution (a variable value containing `{{...}}` is emitted literally, never re-evaluated), `WebUtility.HtmlEncode` on all variables in `text/html` renders, and strict URI-scheme validation (`http`, `https`, `mailto`, `tel` allowed; `javascript`, `vbscript`, `data`, `file`, `blob`, `about`, `chrome`, `resource` and other non-allowlisted schemes rejected) after stripping leading whitespace/control chars and all ASCII tab (`U+0009`), LF (`U+000A`), and CR (`U+000D`) characters (preventing `java<TAB>script:` bypasses).
   - *Hazard:* Migrating a SendGrid template that injects HTML fragments or `data:`/`javascript:` URLs via variables will fail Mailer rendering (`422` / `TemplateRenderException`), and must never be worked around by disabling encoding.

2. **Header / CRLF Injection and Sender Spoofing:**
   - *SendGrid:* Accepts raw `from.email`, `from.name`, and arbitrary `headers` map.
   - *Mailer:* Rejects arbitrary `From` addresses; `senderIdentityId` must reference a pre-verified `SenderIdentity` owned by the `X-Api-Key` scope (`403 urn:mailer:problem:forbidden-sender`). On the separate SMTP boundary, `PublicSmtpSubmissionHandler` rejects bare CR/LF and malformed headers.

3. **Tenant / Scope Widening and Cross-Tenant Enumeration:**
   - *SendGrid:* Supports `On-Behalf-Of` subuser impersonation headers on parent API keys.
   - *Mailer (`MessageIntakeEndpoints.cs`, `MessageStatusEndpoints.cs`, `BatchEndpoints.cs`):* Derives `Scope` (`TenantId`, `AppId`, `StreamId`) exclusively from verified `X-Api-Key` claims (`TryResolveScope`). Request body/header overrides are impossible, and `GET /v1/messages/{messageId}` returns an identical `404` for both missing and foreign-scope IDs.

4. **Silent-Drop Hazard for Unsupported SendGrid Fields:**
   - If a future compatibility layer silently ignored `attachments[]`, `content[]`, `cc`/`bcc`, `send_at`, `tracking_settings`, or `On-Behalf-Of`, callers would believe attachments or scheduled delays were honored. Any future adapter **must fail closed** (`400`/`422` `ApiProblem`) when unsupported SendGrid fields are present.

5. **Retry Duplicate-Send vs. Idempotency-Conflict Hazard:**
   - SendGrid callers accustomed to blind retries on `5xx`/timeouts must not generate a fresh `Idempotency-Key` per retry (causes duplicate sends) and must not mutate the payload under an existing key (`409 urn:mailer:problem:idempotency-conflict`).
   - In `POST /v1/messages/batch`, an ambiguous `503` (`precommit-unavailable`) means at least one item's commit/readback could not be confirmed; the caller must retry the batch with the **same `itemKey`s**, not treat it as a permanent rejection (`BatchIntakeService.cs`).

6. **Delivery-Outcome Conflation Hazard:**
   - SendGrid `202` and `delivered` webhook events are often treated as end-to-end delivery. Mailer separates `queued` (`202` intake) -> `accepted_by_transport` (local handoff) -> `remote_accepted` (`DeliveryEventV1`, never proof of inbox placement), and quarantines post-handoff timeouts as `unknown` rather than blindly resending (`CORE_CONTRACT.md`, `contracts.ts`).

---

## 5. Minimum Contract Tests Required Before Any Compatibility Claim

Before any future SendGrid compatibility adapter or subset claim is made, an independently reviewed test suite must pass against **all** of the following contract assertions (none of these are claimed as SendGrid-parity proof today):

1. **Fail-Closed Unsupported-Field Rejection:** Requests carrying `content[]` (inline HTML/text), `attachments[]`, `cc`/`bcc`, `send_at`, `headers`, `tracking_settings`, or `On-Behalf-Of` are explicitly rejected (`400`/`422` `ApiProblem`)—never silently stripped.
2. **Template Version Pinning & Flat Variables:** Requests without an integer `templateVersion` or with nested/non-string `variables` are rejected before enqueue; valid flat string variables render identically in `SafeTemplateRenderer`.
3. **Sanitization & Smuggling Defense:** HTML-special characters (`<`, `>`, `"`, `'`, `&`) in variables are encoded in HTML output; `{{nested}}` variable values are not double-evaluated; `javascript:`, `data:`, `vbscript:`, and `java\tscript:` / `java\nscript:` URI values are rejected.
4. **Idempotency Replay, Conflict, and `503` Recovery:** Same `Idempotency-Key` + identical canonical payload returns `202` with the original `messageId` and `recipientIds` without double-charging quota; same key + modified payload returns `409` (`urn:mailer:problem:idempotency-conflict`); `503` / timeout retry with the same key resolves cleanly.
5. **Batch Bounds & Partial Validation:** `POST /v1/messages/batch` enforces `100` items max, `128`-char unique `itemKey`, `512 KiB` raw UTF-8 cap (`413` on overshoot, including streaming requests), returns `202` with independent `accepted`/`rejected` per `itemKey`, and deduplicates reordered retries by `itemKey`.
6. **RFC 9457 Error & `Retry-After` Contract:** `400`, `401`, `403`, `404`, `409`, `413`, `429`, and `503` responses emit `application/problem+json` with `type`, `title`, `status`, `detail`, `instance`, `timestamp`; `429` and retryable `503` include positive `Retry-After` seconds; `404` masks foreign-scope vs. missing `messageId`.
7. **Scope Isolation & Normalized Feedback Provenance:** `X-Api-Key` scope cannot be widened by payload/header fields; `GET /v1/messages/{messageId}` and `DeliveryEventV1` never leak provider message IDs or conflate `accepted_by_transport` / `remote_accepted` with inbox delivery.

*Note on existing local Mailer tests:* Mailer already has native unit/contract tests in `services/mailer/tests/Mailer.Tests/` (such as `MessageIntakeEndpointTests.cs`, `BatchIntakeTests.cs`, `BatchContractTests.cs`, `TemplateRendererTests.cs`, `QuotaPolicyTests.cs`, `FeedbackConformanceTests.cs`) and `services/mailer/clients/typescript/test/client.test.ts` (`7/7` passing in `MLR-0094`). Those tests verify Mailer's own contracts only and do not test a SendGrid wire adapter.

---

## 6. Verification Checks and Open Acceptance Items

### Checks Executed (`MLR-0245`)

- `dotnet --list-sdks`: `11.0.101 [C:\Program Files\dotnet\sdk]` (exit `0`).
- `python -B "C:/Projects/Mailer-Runner-0269/autopilot/mailer_external.py" check --deep`: `valid: true`, `score: "8/8"`, `stories: 323`, all 8 pillars `PASSED` (exit `0`).
- `git diff --check` and redacted staged secret scan (`gitleaks.exe protect --staged --no-banner --redact`): run prior to commit (recorded in submission evidence).

### Open Acceptance Items

- **Independent matching-commit review:** Required for `MLR-0245` before transition to `Done`.
- **No live SendGrid execution:** SendGrid v3 semantics are documented-contract only; no live SendGrid API calls or credentials were used.
- **Staging SMTP compatibility:** Remains tracked in `MLR-0213`.
- **Compatibility adapter / alias implementation:** Out of scope for `MLR-0245`; requires separate owner approval and dedicated implementation/test stories before any compatibility claim is published.
