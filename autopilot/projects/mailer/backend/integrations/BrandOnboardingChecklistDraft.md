# Reusable Brand Onboarding Checklist Draft (MLR-0323)

- **Story:** `MLR-0323` — Draft reusable Mailer onboarding from the accepted VisionScan inventory (local companion to `MLR-0141`).
- **Gate:** `MAILER_LOCAL_EXTERNAL_BASELINE` ([remaining-backlog-evidence-baseline.json](../../governance/decisions/remaining-backlog-evidence-baseline.json)).
- **Artifact scope:** `autopilot/projects/mailer/backend/integrations/BrandOnboardingChecklistDraft.md` (this file only; no application code, infrastructure, DNS, credential, or ledger edits).
- **Status boundary:** Reusable local checklist draft only. Actual runtime verification and owner signoff remain held under `MLR-0141` (`G2A_SIGNOFF`), `MLR-0008`, `MLR-0009`, and each brand pilot story. No live email, provider mutation, DNS write, or production configuration is authorized here.

---

## 1. Verified Inputs and Attributable Receipts

Every cited input below was verified against its pinned local file or attributable native story receipt in `C:/Projects/Mailer`.

| Input / Receipt | Role | Attributable Receipt / Revision |
| --- | --- | --- |
| `MLR-0094` — [client.ts](../../../../../services/mailer/clients/typescript/src/client.ts), [client.test.ts](../../../../../services/mailer/clients/typescript/test/client.test.ts) | Typed server-side TypeScript client (`POST /v1/messages`, `GET /v1/messages/{messageId}`, `Idempotency-Key`, `MailerApiError`, `DEFAULT_TIMEOUT_MS = 30_000`) | `Done` · commit `e0216639180bc0645934b164bf34bdcb615a77af` (`claimId`: `4779151d88c14bb195d7477e20d8741e`) |
| `MLR-0109` — [VisionScanPilotInventory.md](./VisionScanPilotInventory.md) | Accepted VisionScan integration inventory (S3 `Vision.Scan.BFF` dry-run vs. S2 `apps/vision-scan` unwired contact alerts, sample boundary, gaps) | `Done` · commit `c39d7ae63cc99ad36fa55790ccdbb3ce08d12e9b` (`claimId`: `7ff0c12b90fb4803aabaf543797d07ca`) |
| `MLR-0120` — [SesIdentityProvisioning.md](../evidence/SesIdentityProvisioning.md) | Mumbai (`ap-south-1`) CloudFormation import (`IMPORT_COMPLETE`, `IN_SYNC`) of `mail.visionscan.tech` (`AWS::SES::EmailIdentity`) and `visionscan-transactional` (`AWS::SES::ConfigurationSet`) | `Done` · commit `629425189c41f0bb2a2efd6053e9b1fce64cdfcc` (`claimId`: `25148540e65a4b2996fe5f59ff50dd24`) |
| `MLR-0199` — [PublicDeveloperQuickstart.md](../docs/PublicDeveloperQuickstart.md) | HTTP v1 and `Mailer.Clients.DotNet` quickstart, status-code handling (`202`, `400`, `401`, `403`, `404`, `409`, `413`, `422`, `429`, `503`), developer-key lifecycle, local `44/44` contract run | `Done` · commit `20cb0fd4a2e3d29bcc28f4cf89efd81de5807cb0` (`claimId`: `6617a03c85714068ba9dcc87046b157e`) |
| `MLR-0003` — [AppOwnerConfirmations.md](../discovery/AppOwnerConfirmations.md) | Accountable owner (Saransh Dwivedi, relayed), three confirmed planning categories (S1, S2, S3), and `Unknown` deployed runtime baseline | `Done` · commit `99031692c7e73438b4fc99e83fb9f15a933803f3` |
| `MLR-0115` — [SesAccessGranted.md](../evidence/SesAccessGranted.md) | Granted `ap-south-1` SES production access (`Essentials`, `50,000` / `24h`, `14` / `sec`, AWS Support case `179846791800509`) | `Done` · commit `36222b9e7f530b504ea35a4278d9e75c3516411d` (`claimId`: `2ac9865ad156410cb3a534e8c891351e`) |
| `MLR-0102` — [SandboxRelease.md](../evidence/SandboxRelease.md) | Local sandbox smoke contract (`sandbox-e2e.ps1`) and environment constraints | `Done` · commit `01c583e24ab91bcd2da2cf5e090f3116c27a87b1` |
| `MLR-0322` — [VisionScanDnsPreflight.md](../evidence/VisionScanDnsPreflight.md) | Timestamped (`2026-12-31T16:22:44Z`) read-only DNS reconciliation for `mail.visionscan.tech`, `bounce.mail.visionscan.tech`, `_dmarc.mail.visionscan.tech`, and `visionscan.tech` | Local preflight record (`MAILER_LOCAL_EXTERNAL_BASELINE`) |
| [CORE_CONTRACT.md](../../docs/CORE_CONTRACT.md) | HTTP v1 `POST /v1/messages`, `GET /v1/messages/{id}`, worker lease/admission, `Unknown` quarantine, and fake-only local invariants | Contract baseline |
| [remaining-backlog-evidence-baseline.json](../../governance/decisions/remaining-backlog-evidence-baseline.json) | `MAILER_LOCAL_EXTERNAL_BASELINE` (`2026-12-31T04:58:04.885113+00:00`) | Owner baseline |

---

## 2. Reusable Brand Onboarding Checklist & Required Brand-Owner Proof

Every brand or application onboarding onto Mailer HTTP v1 must complete the eight checks below and attach the corresponding proof before requesting pilot or production route approval.

### 2.1 Runtime and SDK Owner
- [ ] Identify the accountable application owner and server-side runtime (e.g., ASP.NET/.NET `net10.0` built with .NET SDK `11.0.101`, or Node/TypeScript server runtime).
- [ ] Select the server-side integration client:
  - **.NET:** `Mailer.Clients.DotNet` (`MailerClient` in [Mailer.Clients.DotNet.csproj](../../../../../services/mailer/src/Mailer.Clients.DotNet/Mailer.Clients.DotNet.csproj), currently `<IsPackable>false</IsPackable>`) or a typed `HttpClient` calling `POST /v1/messages` (as in `Vision.Scan.BFF` `AdminNotificationDeliveryAdapter`).
  - **TypeScript:** Server-only `fetch` client in [client.ts](../../../../../services/mailer/clients/typescript/src/client.ts) (note: `package.json` exports currently expose `./dist/contracts.js` only; direct relative import or future packaging update is required).
- [ ] Confirm `X-Api-Key` and Mailer origin are injected strictly on the server, never embedded in browser/client bundles, URLs, query strings, outbox rows, or logs.
- [ ] Confirm reference samples ([SourceOutboxSample.cs](../../../../../services/mailer/samples/dotnet/SourceOutboxSample.cs), [source-outbox.ts](../../../../../services/mailer/clients/typescript/samples/source-outbox.ts)) are not treated as production wiring.
- **Proof brand owner must attach:**
  1. Named accountable owner and server runtime/repository commit pin.
  2. Exact source path of the server-side adapter/client and confirmation that `X-Api-Key` is server-only and redacted from logs.

### 2.2 Tenant, Application, Stream & Sender Identity
- [ ] Provision a server-scoped credential (`POST /v1/developer-keys` on the separate developer-key admin path; a send key cannot manage credentials) bound to the exact `(tenant, application, stream)` tuple.
- [ ] Confirm Mailer derives `(tenant, application, stream)` from `X-Api-Key` on `POST /v1/messages`; note from `MLR-0199` that `GET /v1/messages/{id}` scopes by tenant and application without independent stream filtering.
- [ ] Bind an approved `senderIdentityId`, verified SES/provider sending identity, configuration set, custom `MAIL FROM`, Easy DKIM, SPF, and DMARC alignment.
- [ ] Register and publish the immutable `templateId` and `templateVersion` (`>= 1`) with named template variables; avoid raw MIME, marketing blasts, or attachments under the v1 transactional baseline.
- **Proof brand owner must attach:**
  1. Non-secret credential metadata (key ID, tenant/app/stream scope, purpose, expiry; never the raw key).
  2. Provider provisioning & drift/status receipt (comparable to `MLR-0120` `SesIdentityProvisioning.md` showing `VerifiedForSendingStatus=true`, `ConfigurationSetName`, DKIM `SUCCESS`, and `MAIL FROM` `SUCCESS`).
  3. Timestamped read-only DNS readback (`MX`, `TXT`/SPF, `_dmarc`, and DKIM selector records) plus received-header alignment evidence when live-gated.
  4. Published `templateId` and `templateVersion` reference.

### 2.3 Source Event ID & Outbox Mapping
- [ ] Map each transactional workflow to an explicit, low-risk source event type (e.g., `vision.signup.welcome` post-verification welcome; exclude OTP/password-reset/verification-token issuance per `MLR-0003` and `CORE_CONTRACT.md`).
- [ ] Stage the outbox record inside the source application's business transaction with a deterministic, immutable source event ID (e.g., `welcome:{userId:N}` and `correlationId = outboxId.ToString("D")`). Never derive the source event ID from an auth token or mutable recipient address.
- [ ] Persist the exact mapped template metadata and bounded variables (`QuickStartUrl`, etc.) so retries never alter payload shape.
- **Proof brand owner must attach:**
  1. Source code pin showing transactional outbox enqueue and canonical `sourceEventId` / `correlationId` construction.
  2. Contract validation evidence confirming `422` is not triggered on valid variables and `400`/`413` bounds are respected.

### 2.4 Consent & Low-Risk Basis
- [ ] Document the transactional or consent basis for the event category and verify recipient eligibility fails closed before enqueue/dispatch (e.g., user exists in tenant, `Status == Active`, `IsLoginVerified == true`, address matches account login).
- [ ] Confirm privacy, PII minimization, and retention requirements are cleared under `MLR-0008` before any non-synthetic recipient data is used.
- [ ] Confirm existing opt-outs/suppressions are preserved with no silent opt-out revival.
- **Proof brand owner must attach:**
  1. Owner-confirmed workflow classification and eligibility guard code pin.
  2. `MLR-0008` privacy/retention signoff reference (for any live/non-`.invalid` cohort).

### 2.5 Idempotency & Uncertain-Outcome Handling
- [ ] Send a single-value `Idempotency-Key` header equal to the canonical source event ID on every `POST /v1/messages` attempt.
- [ ] Verify replay with the identical key and payload returns `202` with the original `messageId`, and payload drift on the same key returns `409` for reconciliation rather than creating a second send.
- [ ] Handle `429` (`Retry-After`), `503`, timeouts (`DEFAULT_TIMEOUT_MS = 30_000`), and malformed/network errors by retaining the exact same key and payload within the supported retry window, or quarantining as `Unknown` / dead-lettered (`DeliveryUncertain`) with **zero** blind resends and **zero** silent fallback to legacy SMTP/SendGrid.
- **Proof brand owner must attach:**
  1. Automated test or dry-run transcript demonstrating: first `202`, same-key replay returning the same `messageId`, `409` conflict on modified payload, and timeout/`503`/malformed quarantine without duplicate HTTP calls or legacy fallback (comparable to `MLR-0108`).

### 2.6 Suppression & Feedback Parity
- [ ] Verify pre-send suppression enforcement and scoped query/export access (`GET /v1/suppressions`, `GET /v1/suppressions/export`) using the server credential.
- [ ] Confirm `POST /v1/suppressions/{id}/override` refuses confirmed complaints (`urn:mailer:problem:complaint-override-forbidden`) and that late complaints block future sends without erasing prior facts.
- [ ] Verify SES/provider feedback event destinations (bounces, complaints, deliveries) and Mailer's feedback consumer (`MLR-0121` / `MLR-0321`) are wired and scoped before live traffic; preserve late callbacks on incumbent providers during transition.
- **Proof brand owner must attach:**
  1. Scoped suppression test receipt (suppressed recipient blocked at admission; confirmed complaint override refused).
  2. Provider configuration-set event-destination readback and Mailer feedback consumer health/test receipt.

### 2.7 Monitored Test (Local Fixture -> Controlled Pilot)
- [ ] **Local fixture verification:** Run against a loopback Mailer host (`http://127.0.0.1:<port>`), isolated PostgreSQL fixture, fake delivery, and `.invalid` synthetic addresses (`ada@example.invalid`), confirming `202` intake, replay, `200` status read, and single message/outbox row persistence (as in `MLR-0199`).
- [ ] **Controlled pilot (only after `MLR-0009` and brand pilot gate approval):** Execute a bounded, allowlisted-recipient monitored test with explicit rate/quota limits, expiry, and received-header inspection.
- **Proof brand owner must attach:**
  1. Actual local test command output and pass counts (e.g., focused contract/integration suite under .NET `11.0.101` or `node --test`).
  2. For live/pilot gates: allowlist definition, bounded quota/expiry record, monitored test run log, and received-header alignment evidence.

### 2.8 Pause & Failback / Rollback
- [ ] Configure a source-side global outbound kill switch (e.g., `AdminNotifications:OutboundEnabled = false` to defer without dropping outbox rows) and an exclusive per-account route freeze (e.g., `AdminNotifications:WelcomeMailer = null` stops new `mailer-v1` staging while preserving already-frozen rows).
- [ ] Verify Mailer-side tenant pause (`OperatorEndpoints` / `OperatorCommandPolicy`) and dead-letter replay eligibility gates (`IOperatorReplayEligibility`).
- [ ] Define drain/reconciliation steps for rollback: pause new Mailer staging, drain/reconcile in-flight rows, never dual-send or resend `Accepted` or `Unknown` rows over the incumbent provider, and keep incumbent capability operational until separately approved retirement.
- **Proof brand owner must attach:**
  1. Config-only pause/rollback test receipt proving new work stops routing to Mailer while `Accepted` and `Unknown` rows are not re-sent via legacy.
  2. Operator pause audit receipt and approved drain/reconcile runbook reference.

---

## 3. VisionScan Setup vs. Missing Route Readback vs. Unapproved Brand Pilots

| Category | Verified / Known State | Explicit Boundary / Missing Proof |
| --- | --- | --- |
| **Known VisionScan Setup** | **S3 (`Vision.Scan.BFF`):** `vision.signup.welcome` outbox (`welcome:{userId:N}`), `AdminNotifications:OutboundEnabled`, exclusive route freeze (`WelcomeMailer`), `HttpClient("mailer-v1")`, and 6-case SQL + in-memory `WelcomeHandler` dry-run verified (`MLR-0108`, `MLR-0109`).<br>**SES Mumbai (`ap-south-1`):** Production access granted (`50,000/24h`, `14/sec`, `MLR-0115`); `mail.visionscan.tech` and `visionscan-transactional` imported into CloudFormation (`IMPORT_COMPLETE`, `IN_SYNC`, `MLR-0120`) with `VerifiedForSendingStatus=true`, Easy DKIM `SUCCESS`, custom `MAIL FROM` `bounce.mail.visionscan.tech` `SUCCESS`.<br>**DNS (`MLR-0322`):** Read-only DNS verified for `bounce.mail.visionscan.tech` (`MX` + `TXT` SPF) and `_dmarc.mail.visionscan.tech` (`v=DMARC1; p=none`), distinct from apex `visionscan.tech` Gmail `MX`.<br>**SDKs & Quickstart:** TypeScript client (`MLR-0094`) and HTTP v1 / `Mailer.Clients.DotNet` quickstart (`MLR-0199`, `44/44` local contract tests) verified locally. | Local source, CloudFormation import, and read-only DNS only. Does **not** prove live `Mailer.Api` + `Vision.Scan.BFF` integration, deployed runtime config, or inbox delivery. |
| **Missing Route Readback & Runtime Gaps** | None of these are established in the current local baseline: | 1. Deployed `Vision.Scan.BFF` `AdminNotifications:OutboundEnabled`, `WelcomeMailer`, `SenderIdentityId`, `TemplateId`, `TemplateVersion`, and live SendGrid/incumbent settings (`Unknown`).<br>2. SES event destinations (`Monitoring not set up`, zero event destinations on `visionscan-transactional` per `MLR-0115`) and live Mailer feedback consumer (`MLR-0121`).<br>3. The 3 SES DKIM selector token names (`<selector1..3>._domainkey.mail.visionscan.tech` per `MLR-0322`) and received-header alignment.<br>4. Live `Mailer.Api` + `Vision.Scan.BFF` end-to-end execution (and local `sandbox-e2e.ps1` `mailer-test-postgres-shared` container is absent in this environment per `MLR-0109`).<br>5. Packaging gaps: `Mailer.Clients.DotNet` has `<IsPackable>false</IsPackable>`, and TS `package.json` exports only `./dist/contracts.js`. |
| **Unapproved Brand Pilots & Held Gates** | Candidate surfaces identified in discovery (`MLR-0003`) are not approved for live routing: | 1. **S2 Vision Angular SSR Contact (`apps/vision-scan`):** Inventoried only; **not** wired to Mailer and **not** approved for pilot.<br>2. **S1 Shared Coefficiant (`MLR-0144` / `MLR-0145`)** and **Scapier (`MLR-0142` / `MLR-0143`):** Conditional / unapproved.<br>3. **Held human & safety gates:** `MLR-0008` (privacy/retention), `MLR-0009` (live canary/safety), `MLR-0139` / `MLR-0140` (Vision route/canary/rollback), `MLR-0141` (`G2A_SIGNOFF` for final `BrandOnboarding.md`). |

---

## 4. Open Acceptance Items & Handoff

- **Left to `MLR-0141` (`BrandOnboarding.md`, `G2A_SIGNOFF`):** Finalize reusable onboarding signoff once `MLR-0138` and `MLR-0140` are `Done` and owner authorization is granted.
- **Left to each brand pilot story (`MLR-0139`/`MLR-0140`, `MLR-0144`/`MLR-0145`, `MLR-0142`/`MLR-0143`):** Actual deployed runtime verification, tenant/app/stream credential issuance, template registration, SES feedback destination + consumer proof, received-header alignment, monitored canary execution, and owner signoff.
- **Local verification boundary for `MLR-0323`:** Documentation-only artifact; verified cited inputs against pinned receipts/sources, `dotnet --list-sdks` (`11.0.101`), `git diff --check`, redacted staged secret scan (`gitleaks`), and `mailer_external.py check --deep`.
