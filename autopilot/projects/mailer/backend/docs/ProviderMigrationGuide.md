# Provider Migration Guide: SendGrid, Mailgun, Postmark, and Amazon SES to Mailer

- **Story:** `MLR-0216`
- **Status:** Drafted from documented vendor contracts and verified Mailer local source/tests; actual staging compatibility remains in `MLR-0213`.
- **Gate:** `MAILER_LOCAL_PARALLEL_BACKLOG` (`autopilot/projects/mailer/governance/decisions/local-parallel-backlog.json`)
- **Predecessors:** `MLR-0199` (`autopilot/projects/mailer/backend/docs/PublicDeveloperQuickstart.md`), `MLR-0100` (`services/mailer/tests/Mailer.Tests/FeedbackConformanceTests.cs`)

---

## 1. Validation Status and Scope Boundary

Every mapping in this guide is labeled with its current validation status:

| Category | Validation Status | Basis / Remaining Gate |
|---|---|---|
| Mailer HTTP v1 API, .NET SDK, TypeScript SDK, `ApiProblem`, and durable intake semantics | **Verified locally (source & fixture tests)** | Inspected in `MessageIntakeEndpoints.cs`, `ApiProblem.cs`, `MailerClient.cs`, `client.ts`, `contracts.ts`, and `PublicDeveloperQuickstart.md` (44/44 focused contract tests noted in `MLR-0199`). |
| Normalized delivery/feedback event semantics and provenance | **Verified locally (conformance fixtures)** | Inspected in `FeedbackConformanceTests.cs` (`MLR-0100`) and `contracts.ts`. |
| Authenticated SMTP submission boundary (`PublicSmtpSubmissionHandler`) | **Verified locally (in-process/loopback fixture, `PublicBindEnabled = false`)** | Inspected in `PublicSmtpSubmission.md` and `PublicSmtpSubmissionHandler.cs` (`MLR-0211` / `MLR-0212`). |
| SendGrid, Mailgun, Postmark, and Amazon SES request/response semantics | **Documented vendor contracts (not executed live)** | Based on public vendor API documentation; no live vendor accounts, credentials, or sends were executed. |
| Staging SMTP compatibility, live DNS, live SES/SMTP egress, and production activation | **Pending (out of scope for `MLR-0216`)** | Actual staging compatibility stays in `MLR-0213`; live provider, DNS, and deployment gates remain separate owner approvals. |

---

## 2. Mailer SDK Operations Surface

Mailer exposes two typed server-side SDKs over the HTTP v1 contract (`POST /v1/messages` and `GET /v1/messages/{messageId}`):

| Operation | HTTP v1 Route | .NET SDK (`Mailer.Clients.DotNet.MailerClient`) | TypeScript SDK (`services/mailer/clients/typescript/src/client.ts`) |
|---|---|---|---|
| Submit transactional message | `POST /v1/messages` (requires `X-Api-Key` and `Idempotency-Key`) | `SubmitAsync(MessageIntakeDto request, string idempotencyKey, CancellationToken)` -> `MessageAcceptedDto` (`202`) | `submit(request: MessageIntakeRequest, idempotencyKey: string, options?: MailerRequestOptions)` -> `MessageAccepted` (`202`) |
| Read per-recipient status | `GET /v1/messages/{messageId}` (requires `X-Api-Key`) | `GetStatusAsync(Guid messageId, CancellationToken)` -> `MessageStatusResponse` (`200`) | `getStatus(messageId: string, options?: MailerRequestOptions)` -> `MessageStatusResponse` (`200`) |
| Client construction | Server-injected origin + scoped key | `new MailerClient(baseUrl, apiKey, timeout)` or `MailerClientExtensions.Create(MailerClientOptions)` | `new MailerClient(baseUrl, apiKey, options?: MailerClientOptions)` |

Key invariants enforced by both SDKs (`MailerClient.cs`, `client.ts`, `CORE_CONTRACT.md`):
- **Server-derived scope:** `TenantId`, `AppId`, and `StreamId` are derived exclusively from the `X-Api-Key` grant on the server, never from request body fields or headers.
- **Pre-verified sender:** Requests specify `senderIdentityId` (an approved `SenderIdentity` owned by the authenticated scope) rather than an arbitrary `From` email string.
- **Template-only transactional intake:** Requests specify `templateId`, `templateVersion`, and optional `variables` (`Record<string, string>` / `Dictionary<string, string>`), plus optional `expiresAt` and `correlationId`.
- **No provider leakage:** Responses (`MessageAccepted` / `MessageStatusResponse`) never expose vendor message IDs, route IDs, or raw transport receipts.

---

## 3. Vendor-to-Mailer SDK Mappings

### 3.1 SendGrid (Web API v3 — `POST /v3/mail/send`)

| SendGrid v3 Concept | Mailer SDK Equivalent | Migration Notes & Semantic Differences |
|---|---|---|
| `Authorization: Bearer <SG_KEY>` | `X-Api-Key` configured on `MailerClient` | Mailer binds `TenantId`, `AppId`, and `StreamId` to the key; subuser/on-behalf-of headers have no client override. |
| `from.email` / `from.name` | `senderIdentityId` | Must reference a pre-verified `SenderIdentity` in the key's scope; inline unverified `From` addresses are rejected (`403`). |
| `personalizations[].to` | `recipients: [{ address }]` | Mailer accepts up to `10` recipients (`IntakeLimits.DefaultMaxRecipients`) sharing one `templateId`, `templateVersion`, and `variables` map. |
| `template_id` + `dynamic_template_data` | `templateId` + `templateVersion` + `variables` | Mailer requires an explicit immutable `templateVersion` (integer) and flat string `variables`, not nested JSON objects. |
| `custom_args` / `X-Message-ID` | `correlationId` (optional) + `Idempotency-Key` header | `correlationId` is an opaque client reference; deduplication uses the required `Idempotency-Key` header. |
| `202 Accepted` + `X-Message-Id` header | `202 Accepted` body (`messageId`, `status: "queued"`, `recipientIds`, `acceptedAt`) | Mailer `202` guarantees atomic commit of message, recipients, quota reservation, idempotency record, and outbox row before returning. |
| Event Webhook (`processed`, `delivered`, `bounce`, `spamreport`) | `GET /v1/messages/{messageId}` (`GetStatusAsync` / `getStatus`) or normalized `DeliveryEventV1` | Mailer distinguishes `accepted_by_transport` and `remote_accepted` from inbox delivery; `remote_accepted` is never evidence of inbox placement. |

### 3.2 Mailgun (Messages API v3 — `POST /v3/{domain}/messages`)

| Mailgun v3 Concept | Mailer SDK Equivalent | Migration Notes & Semantic Differences |
|---|---|---|
| HTTP Basic `api:<KEY>` + `{domain}` path parameter | `X-Api-Key` + `senderIdentityId` | Mailer removes domain selection from the URL; tenant, app, stream, and sender ownership are enforced server-side from the credential and `senderIdentityId`. |
| `from` | `senderIdentityId` | Verified sender identity required; arbitrary display/domain spoofing is rejected (`403`). |
| `to` (comma-separated or repeated form fields) | `recipients: [{ address }]` | Up to `10` recipients per `POST /v1/messages` call; split larger batches into separate calls with distinct `Idempotency-Key` values. |
| `template` + `t:version` + `h:X-Mailgun-Variables` | `templateId` + `templateVersion` + `variables` | Both `templateId` and `templateVersion` are mandatory in Mailer; inline `html` / `text` parameters are unsupported in HTTP v1. |
| `200 OK` (`{ id, message }`) | `202 Accepted` (`MessageAccepted`) | Mailer returns `202` with `messageId` and per-recipient `recipientIds`; `GET /v1/messages/{messageId}` polls per-recipient status. |

### 3.3 Postmark (`POST /email` and `POST /email/withTemplate`)

| Postmark Concept | Mailer SDK Equivalent | Migration Notes & Semantic Differences |
|---|---|---|
| `X-Postmark-Server-Token` (bound to one Server + Stream) | `X-Api-Key` (bound to `TenantId`, `AppId`, `StreamId`) | Closest structural match: both bind the credential to a stream, though Mailer derives scope strictly from `X-Api-Key` and ignores `MessageStream` body overrides. |
| `From` | `senderIdentityId` | Resolved via verified `SenderIdentity` rather than raw email string. |
| `To` (comma-separated string) | `recipients: [{ address }]` | Structured array of `{ address }` objects; `Cc` and `Bcc` are not separate fields in `MessageIntakeRequest`. |
| `TemplateId` / `TemplateAlias` + `TemplateModel` | `templateId` + `templateVersion` + `variables` | Mailer requires explicit `templateVersion` pinning so template edits never mutate in-flight or retried submissions. |
| `Tag` / `Metadata` | `correlationId` (single opaque string) | Mailer does not store arbitrary key/value `Metadata` bags on intake. |
| `200 OK` (`MessageID`, `SubmittedAt`, `ErrorCode: 0`) | `202 Accepted` (`messageId`, `status: "queued"`, `recipientIds`, `acceptedAt`) | Mailer rejects failures with non-2xx HTTP status + RFC 9457 Problem Details rather than `200 OK` with an `ErrorCode`. |

### 3.4 Amazon SES (SES v2 — `SendEmail`)

| Amazon SES v2 Concept | Mailer SDK Equivalent | Migration Notes & Semantic Differences |
|---|---|---|
| IAM SigV4 credentials + `FromEmailAddressIdentityArn` | `X-Api-Key` + `senderIdentityId` | Mailer uses server-side `X-Api-Key` over HTTPS/loopback HTTP; no AWS SDK or SigV4 signing in application code (`CORE_CONTRACT.md`). |
| `Destination.ToAddresses` | `recipients: [{ address }]` | Bounded to `10` recipients per request (`IntakeLimits.DefaultMaxRecipients`); `CcAddresses` and `BccAddresses` are not part of HTTP v1 intake. |
| `Content.Template` (`TemplateName`, `TemplateData`) | `templateId`, `templateVersion`, `variables` | Mailer adds mandatory `templateVersion` immutability and flat `string -> string` `variables`. |
| `ConfigurationSetName` / `EmailTags` | Server-derived `StreamId` + `correlationId` | Routing and feedback streams are server-owned; clients cannot select routes or configuration sets. |
| `SendEmailResponse.MessageId` | `MessageAccepted.messageId` + `recipientIds` | Mailer issues an internal `messageId` and per-recipient `recipientIds` on `202`; provider IDs are never returned on `GET /v1/messages/{messageId}`. |

---

## 4. Idempotency Semantics

SendGrid (`POST /v3/mail/send`), Mailgun (`POST /v3/{domain}/messages`), Postmark (`POST /email`), and Amazon SES (`SendEmail`) do **not** provide a native request-level idempotency key on message submission: retrying after a network timeout or `5xx` can create duplicate sends.

Mailer makes idempotency mandatory on `POST /v1/messages`:
1. **Required header:** Both `MailerClient.SubmitAsync` (.NET) and `MailerClient.submit` (TypeScript) require a non-empty single-value `Idempotency-Key` header (for example, the source outbox event ID).
2. **24-hour server retention:** `MessageIntakeEndpoints` retains idempotency keys for `24` hours (`KeyRetention = TimeSpan.FromHours(24)`), scoped to `(TenantId, AppId, StreamId)` and the canonical request hash.
3. **Identical replay (`202`):** Retrying with the exact same `Idempotency-Key` and identical payload returns `202 Accepted` with the original `messageId`, `recipientIds`, and `acceptedAt` without reserving additional quota or creating a second outbox row.
4. **Payload mismatch (`409`):** Reusing an `Idempotency-Key` with a modified payload is rejected with `409 Conflict` (`urn:mailer:problem:idempotency-conflict`).
5. **Uncertain outcomes (timeout / abort / `503`):** When `.NET` throws `MailerClientException` with `IsTimeout == true` (or `503`) or TypeScript throws `MailerApiError` with `kind: "timeout" | "network" | "aborted"` (or `statusCode === 503`), the caller must retry with the **exact same** `Idempotency-Key` and immutable payload—never generate a new key on retry (`MailerClient.cs`, `client.ts`, `PublicDeveloperQuickstart.md`).

---

## 5. Error and Delivery-Outcome Mapping

### 5.1 HTTP v1 Submission and Status Errors

Mailer returns RFC 9457 `application/problem+json` (`ApiProblem.ProblemDetails`) with `type`, `title`, `status`, `detail`, `instance`, `timestamp`, optional `errors`, and `Retry-After` on `429` (and retryable `503`).

| Mailer HTTP Status | `ApiProblem` Type (`ApiProblem.cs`) | Vendor Equivalents | SDK Surface & Caller Action |
|---|---|---|---|
| `400` | `urn:mailer:problem:invalid-request` | SendGrid `400`, Mailgun `400`, Postmark `422` (malformed JSON/address), SES `BadRequestException` | Non-retryable. Fix request fields, `Idempotency-Key`, or recipient syntax before creating a new submission. |
| `401` | `urn:mailer:problem:unauthenticated` | SendGrid `401`, Mailgun `401`, Postmark `401`, SES `InvalidClientTokenId` / `SignatureDoesNotMatch` | Rotate or verify server-side `X-Api-Key`. |
| `403` | `urn:mailer:problem:forbidden-sender` | SendGrid `403` (unverified sender), Mailgun `403`, Postmark `403` (`SenderSignature`), SES `MessageRejected` (unverified identity) | Verify `senderIdentityId` belongs to the key's scope and is verified. |
| `404` (on `GET`) | Problem / Not Found | Vendor message lookup `404` | Foreign-scope and missing `messageId` return the same `404` to prevent cross-tenant enumeration (`PublicDeveloperQuickstart.md`). |
| `409` | `urn:mailer:problem:idempotency-conflict` | *No direct vendor equivalent* (SendGrid/Mailgun/Postmark/SES lack native payload-bound idempotency) | Reconcile the original outbox event; do not mutate payload under an existing `Idempotency-Key`. |
| `413` | `urn:mailer:problem:payload-too-large` | SendGrid `413`, Mailgun `413`, Postmark `413`, SES `MessageRejected` (size limit) | Non-retryable. Reduce payload below the `64 KiB` canonical API intake limit (`MessageIntakeEndpoints.cs`). |
| `422` | Template / semantic validation | Postmark `422` (template error), SES `TemplateDoesNotExistException` / `MissingRenderingAttributeException` | Non-retryable. Ensure `templateId` + `templateVersion` exists, is published, and matches `variables`. |
| `429` | `urn:mailer:problem:rate-limited` | SendGrid `429`, Mailgun `429`, Postmark `429`, SES `TooManyRequestsException` | Retryable. Honor `Retry-After` (`MailerApiError.retryAfterSeconds`) and reuse the **same** `Idempotency-Key`. |
| `503` | `urn:mailer:problem:precommit-unavailable` | Vendor `500` / `502` / `503` | Retryable with bounded backoff and the **same** `Idempotency-Key` (no message was acknowledged). |
| Timeout / Abort / Network | *(No HTTP response)* | Network timeout / socket reset | `.NET`: `MailerClientException.IsTimeout`; TS: `MailerApiError.kind` (`"timeout" \| "network" \| "aborted"`). Retry with the **same** `Idempotency-Key`. |

### 5.2 Per-Recipient Status and Normalized Feedback (`GET /v1/messages/{messageId}` & `DeliveryEventV1`)

| Mailer Status / Event (`contracts.ts`) | Meaning | Vendor Analogues |
|---|---|---|
| `queued` / `leased` | Committed in Mailer outbox or leased by worker | Internal pre-handoff state (no vendor analogue). |
| `accepted_by_transport` | Local transport handoff accepted | Immediate `202`/`200` handoff to transport; **not** inbox delivery. |
| `not_accepted_transient` | Pre-acceptance transient failure; eligible for bounded worker retry | Vendor `4xx`/`5xx` temporary deferral before handoff. |
| `not_accepted_permanent` | Permanent pre-acceptance rejection | Invalid/rejected request or permanent 5xx before handoff. |
| `policy_blocked` | Blocked by Mailer suppression, pause, or abuse hold (`ExternalReputationPolicy`) | Postmark/SendGrid suppression drop before send. |
| `unknown` | Timeout or crash after possible handoff; quarantined, never blindly resent (`CORE_CONTRACT.md`) | Ambiguous transport timeout after handoff. |
| `remote_accepted`, `delay`, `bounce`, `complaint` | Normalized remote feedback (`DeliveryEventV1`, `FeedbackConformanceTests.cs`) | SendGrid/Mailgun/Postmark webhooks, SES SNS bounce/complaint/delivery notifications. |

---

## 6. Unsupported Behavior in Mailer HTTP v1 / SDKs

The following vendor features have **no** equivalent in Mailer HTTP v1 (`POST /v1/messages`, `MailerClient`) and must not be assumed during migration (`CORE_CONTRACT.md`, `PublicDeveloperQuickstart.md`, `contracts.ts`):

- **Raw MIME & inline HTML/text:** `SendRawEmail` (SES), raw MIME bodies, or unversioned inline `html`/`text` payloads are unsupported on `POST /v1/messages`.
- **Attachments:** File attachments (`attachments` in SendGrid, Mailgun, Postmark, SES) are unsupported in the initial transactional contract.
- **Per-recipient personalization & Cc/Bcc:** SendGrid-style per-recipient `substitutions` or separate `Cc`/`Bcc` fields are unsupported; all recipients in `recipients` share one `templateId`, `templateVersion`, and `variables` map (max `10` recipients).
- **Scheduled delivery (`send_at` / `o:deliverytime`):** Mailer supports `expiresAt` (deadline after which an unhanded-off message expires), not future scheduled `deliverAt`.
- **Marketing campaigns, OTP-specific routes, and tracking toggles:** Bulk/marketing blasts, click/open tracking flags, and client-selected provider routes/configuration sets are unsupported.
- **Client-overridable tenancy or raw provider IDs:** Clients cannot pass `tenantId`, `appId`, `streamId`, or vendor message IDs.

---

## 7. Boundary Between the Core HTTP API and SMTP Submission

Mailer defines an authenticated SMTP submission contract (`PublicSmtpSubmission.md`, `PublicSmtpSubmissionHandler.cs`) alongside the HTTP v1 API. They share the same server-derived `Scope`, `SenderIdentity`, `IntakeLimits`, `QuotaReservation`, and `IIntakeTransaction` durability guarantee, but serve different integration boundaries:

| Dimension | Core HTTP v1 API (`POST /v1/messages` + SDKs) | Authenticated SMTP Submission (`PublicSmtpSubmissionHandler`) |
|---|---|---|
| **Intended callers** | Application services using typed `.NET` / `TypeScript` SDKs or HTTP JSON | Legacy apps, appliances, or off-the-shelf libraries emitting RFC 5321/5322 MIME |
| **Transport & auth** | HTTPS (loopback HTTP in local fixture) + `X-Api-Key` header | Implicit TLS or `STARTTLS` (TLS 1.2/1.3 minimum; no plaintext) + `AUTH PLAIN` / `AUTH LOGIN` (`530 5.7.0` before TLS/AUTH) |
| **Content model** | Structured JSON (`templateId`, `templateVersion`, `variables`); `64 KiB` canonical intake limit | Validated RFC 5322 MIME (`From`, `Subject`, `Date`, `Message-ID`, `To`/`Cc`, `Bcc` stripped, no bare CR/LF); `256 KiB` (`262144` bytes) max composed size |
| **Recipient authority** | `recipients` array (max `10`) | `RCPT TO` commands (max `10`; `452 4.5.3` on 11th); MIME `To`/`Cc`/`Bcc` do not add delivery targets |
| **Idempotency** | Required `Idempotency-Key` header + canonical body hash (`202` replay / `409` conflict) | `(Scope, canonical Message-ID / content hash)` (`250 2.0.0 Ok: queued as <MessageId>` replay / `550 5.7.1 Idempotency conflict`) |
| **Status polling** | Returns `messageId` in `202` body for `GET /v1/messages/{messageId}` | Returns SMTP `250 2.0.0 Ok: queued as <MessageId>` only; no HTTP status polling surface in SMTP |
| **Current local status** | Verified in local Kestrel + PostgreSQL fixture (`MLR-0199`) | Verified in-process/loopback fixture (`MLR-0212`) with `PublicBindEnabled = false` and `AllowInvalidDomainsOnly = true`; staging compatibility remains in `MLR-0213` |

---

## 8. Source, Decision, and Evidence References

- **Decision & Gate:** `autopilot/projects/mailer/governance/decisions/local-parallel-backlog.json` (`MAILER_LOCAL_PARALLEL_BACKLOG`), `autopilot/projects/mailer/docs/CORE_CONTRACT.md`
- **Predecessor Docs & Tests:** `autopilot/projects/mailer/backend/docs/PublicDeveloperQuickstart.md` (`MLR-0199`), `services/mailer/tests/Mailer.Tests/FeedbackConformanceTests.cs` (`MLR-0100`)
- **HTTP API & Problem Details:** `services/mailer/src/Mailer.Api/Endpoints/MessageIntakeEndpoints.cs`, `services/mailer/src/Mailer.Api/Endpoints/ApiProblem.cs`
- **SDKs:** `services/mailer/src/Mailer.Clients.DotNet/MailerClient.cs`, `services/mailer/src/Mailer.Clients.DotNet/MailerClientExtensions.cs`, `services/mailer/clients/typescript/src/client.ts`, `services/mailer/clients/typescript/src/contracts.ts`
- **SMTP Boundary:** `autopilot/projects/mailer/backend/architecture/PublicSmtpSubmission.md` (`MLR-0211`), `services/mailer/src/Mailer.Infrastructure/PublicSmtpSubmissionHandler.cs` (`MLR-0212`)
