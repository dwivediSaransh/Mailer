# VisionScan Pilot Integration Inventory (MLR-0109)

**Story:** `MLR-0109` (Parent V3: `09.01`, unit 1/1).
**Artifact scope:** `autopilot/projects/mailer/backend/integrations/VisionScanPilotInventory.md` (single read-only inventory artifact in Mailer on `feature/mailer-core`; no VisionScan source, Mailer source, deployed settings, DNS, or ledger edits).
**Gate & authority:** `VISION_APP_REPO_MLR_0109`, authorized by [local-vision-inventory-mlr-0109-20261228.md](../../governance/decisions/local-vision-inventory-mlr-0109-20261228.md).

---

## 1. Provenance, Inputs & Inspected Checkouts

| Reference | Role | Verified Revision / Record |
| --- | --- | --- |
| `MLR-0003` (`AppOwnerConfirmations.md`) | Accountable owner, three confirmed planning surfaces & source pins | Independently `Done`; `99031692c7e73438b4fc99e83fb9f15a933803f3` |
| `MLR-0102` (`SandboxRelease.md`, `sandbox-e2e.ps1`) | Repeatable local Mailer sandbox smoke command & preflight status | Independently `Done`; `01c583e24ab91bcd2da2cf5e090f3116c27a87b1` |
| `MLR-0107` (`VisionScanEventMap.md`) | `vision.signup.welcome` to `POST /v1/messages` SDK & contract mapping | Independently `Done` |
| `MLR-0108` (`VisionScanDryRun.md`) | Exclusive route freeze & simulated SQL + fake HTTP dry-run evidence | Independently `Done`; `a4f5213c67280e7601069a72e6331f006e1ca606` |
| `autopilot/projects/mailer/docs/CORE_CONTRACT.md` | HTTP v1 `POST /v1/messages`, idempotency, `Unknown` quarantine & fake-only invariants | Contract baseline |
| `C:\Projects\Vision.Scan.BFF\owner-growth-planning` | Local `Vision.Scan.BFF` checkout (`codex/hermes-owner-growth-continuation`) | `HEAD` `99b1ed8f007e7e09f05a3399de3fc2c342fe83cb`; `MLR-0108` commit `4d4b040dc53390be8f12c73c8ffc35e2012b39e8` over `ef1d39dbd679162af49a7b7338b06ffa09056a01` |
| `C:\Projects\Coefficiant` | Local `Coefficiant` checkout (`codex/paused-admin-followup-20261222`) | `HEAD` `4b568a5cdc8590ba75ee109d0461d6f7732efcb0` (`apps/vision-scan` clean) |

---

## 2. Accountable Owner & VisionScan Surfaces

- **Accountable Owner:** **Saransh Dwivedi** (relayed owner-confirmed via delivery-owner thread `6b1f61cb-8aa0-83ee-9e5e-9579a52c7062`: `Sentinel_f60ba03163f88191b4af94c70a075af9` on 2026-12-26 08:07:01 IST, `Sentinel_f564dccf29dc8191925ac7d42ac908ac` on 08:08:11 IST, and `Sentinel_72a51bd850b481918b7e6e52cac57fc5` on 09:19:51 IST, recorded in `MLR-0003`). Evidence is relayed coordination, not a direct signature; deployed runtime, provider account, domain/DNS control, and volume facts remain `Unknown`.
- **Distinct VisionScan Surfaces:**
  1. **S3 Vision BFF Post-Verification Welcome (`vision.signup.welcome`)** — **Dry-run wired and verified in `Vision.Scan.BFF` (`4d4b040d`, `MLR-0108`).**
  2. **S2 Vision Angular SSR Contact Alerts (`POST /contact/submit`, `POST /api-contact/submit`)** — **Source-inventoried (`MLR-0003`); NOT wired to Mailer.**

---

## 3. S3 Vision BFF Post-Verification Welcome (`Vision.Scan.BFF`)

### 3.1 Actual Code Locations

Inspected read-only in `C:\Projects\Vision.Scan.BFF\owner-growth-planning` (`4d4b040dc53390be8f12c73c8ffc35e2012b39e8` / `99b1ed8f007e7e09f05a3399de3fc2c342fe83cb`):

| Role | Exact Source Path | Verified Symbol / Behavior |
| --- | --- | --- |
| HTTP entry point | `src/Vision.Scan.Api/Modules/Identity/AuthenticationController.cs` | `POST /api/v1/Authentication/verify` |
| Verification orchestration | `src/Vision.Scan.Application/Identity/AuthenticationService.cs` (L731–L739) | `VerifyAsync` calls `_welcomeOutboxEnqueuer.StageWelcomeAsync(...)` inside the verification transaction |
| Outbox & job enqueue | `src/Vision.Scan.Infrastructure/Persistence/Repositories/Identity/VisionSignupWelcomeOutboxEnqueuer.cs` | `StageWelcomeAsync`, `WelcomeMessageType = "vision.signup.welcome"`, `MailerRoute = "mailer-v1"`, `WelcomeKey(userId) = "welcome:{userId:N}"`, `QuickStartUrl = "https://visionscan.tech/docs/quickstart/android"` |
| Options & contracts | `src/Vision.Scan.Application/Abstractions/Administration/IAdminNotificationService.cs` (L53–L80) | `AdminNotificationDeliveryOptions` (`SectionName = "AdminNotifications"`, `OutboundEnabled`, `WelcomeMailer`), `WelcomeMailerTemplate(SenderIdentityId, TemplateId, TemplateVersion)`, `AdminNotificationDeliverResult.MailerAcceptanceId` |
| Job handler & service | `src/Vision.Scan.Application/Administration/AdminNotificationJobHandler.cs`; `src/Vision.Scan.Application/Administration/AdminNotificationService.cs` (L978–L1035) | Dispatches `admin.notification.deliver`; records `ProviderReportedSuccess` / `DeliveryUncertain`; dead-letters ambiguous welcome handoffs (`AdminNotification.AmbiguousWelcomeDeliveryHeld`) |
| Delivery adapter | `src/Vision.Scan.Infrastructure/Administration/AdminNotificationDeliveryAdapter.cs` (L62–L84, L204–L358) | `DeliverAsync` -> `DeliverSignupWelcomeAsync` -> `SubmitWelcomeAsync` (`POST /v1/messages` via named `HttpClient("mailer-v1")`) |
| SQL integration tests | `tests/Vision.Scan.IntegrationTests/Identity/VisionSignupWelcomeSqlServerTests.cs`; `tests/Vision.Scan.IntegrationTests/Administration/AdminNotificationSqlServerTests.cs` | Idempotency, eligibility, unknown route rejection, frozen route isolation, and 25-hour replay recovery against local SQL Server + fake `WelcomeHandler` |

### 3.2 Event, Consent & Low-Risk Basis

- **Event & Idempotency:** `vision.signup.welcome` (outbox `MessageType`), dispatched via `admin.notification.deliver` with canonical key `welcome:{userId:N}` (used for both `BackgroundJob.IdempotencyKey` and HTTP `Idempotency-Key`) and `correlationId = outboxId.ToString("D")`.
- **Consent / Low-Risk Basis:**
  - Triggered strictly as a post-verification transactional welcome inside `AuthenticationService.VerifyAsync` (`MLR-0003` owner-confirmed planning category: *"post-verification welcome emails"*), distinct from verification-link/password-reset/OTP token issuance.
  - Delivery fails closed (`WelcomeRecipientNotEligible`) unless the user still exists in the message tenant, `user.Status == UserStatus.Active`, `user.IsLoginVerified` is true, and `user.Login` matches `payload.Email`.
  - Payload is limited to recipient address, `QuickStartUrl`, template metadata, and `correlationId`; no auth tokens, provider credentials, or `X-Api-Key` are staged or logged.
  - **Gate note:** `MLR-0008` (privacy/retention) and `MLR-0009` (live canary/safety) remain pending and unwaived.

### 3.3 Staged Flags & Effective Routing

1. **Global Outbound Switch (`AdminNotifications:OutboundEnabled`):** `bool` (default `false`). When `false`, `AdminNotificationDeliveryAdapter.DeliverAsync` returns `DeferredDelivery(..., "OutboundDisabled", ...)` and preserves the outbox row.
2. **Exclusive Per-Account Route Freeze (`AdminNotifications:WelcomeMailer`):** `WelcomeMailerTemplate?`. At verification time, `VisionSignupWelcomeOutboxEnqueuer.StageWelcomeAsync` freezes `route = mailer is null ? "legacy" : "mailer-v1"` and embeds `mailer` in the outbox payload.
   - Accounts verified while `WelcomeMailer` is `null` remain `"legacy"` even if `WelcomeMailer` is later enabled.
   - Accounts verified while `WelcomeMailer` is configured remain `"mailer-v1"` with their frozen template metadata even if `WelcomeMailer` is later changed or cleared.
   - Unknown routes (e.g. `"mailer-v2"`) and mismatched purposes fail closed (`InvalidWelcomeRoute`, `InvalidWelcomePurpose`) with no fallback to `"legacy"`.
3. **Transport Configuration Guard (`SubmitWelcomeAsync`):** Requires named `HttpClient("mailer-v1")` with `BaseAddress.Scheme == Uri.UriSchemeHttps`, `X-Api-Key` default header, and valid `WelcomeMailerTemplate` (`TemplateVersion >= 1`); otherwise defers (`WelcomeMailerUnconfigured`).

### 3.4 Rollback Mechanics & Evidence

- **Forward-route rollback (config-only):** Setting `AdminNotifications:WelcomeMailer = null` stops staging new `"mailer-v1"` rows and routes newly verified accounts to `"legacy"` without affecting previously staged rows. Setting `AdminNotifications:OutboundEnabled = false` halts all outbound dispatch while preserving outbox rows.
- **No blind resend or legacy fallback on uncertain `"mailer-v1"` handoffs:** Non-`202` responses, malformed receipts, timeouts, and network/IO exceptions return `Failed(..., "WelcomeMailerUncertain", ...)` and dead-letter the outbox (`DeliveryUncertain`), preventing duplicate sends or silent fallback to `"legacy"`.
- **Dry-run evidence (`MLR-0108`):** `AdminNotificationSqlServerTests` verified 6 simulated outcomes (`accepted`, `lost-save`, `timeout`, `ambiguous`, `conflict`, `malformed`) against local SQL Server + in-memory `WelcomeHandler` (`https://mailer.invalid`): `accepted` and `lost-save` recovered to `Completed` after `+25h` clock advance with `0` extra HTTP calls and `0` legacy sends; the 4 uncertain cases reached `DeadLettered` with `0` extra HTTP calls and `0` legacy sends.

---

## 4. S2 Vision Angular SSR Contact Alerts (`Coefficiant`)

- **Actual Code Locations (inspected read-only in `C:\Projects\Coefficiant` at `4b568a5cdc8590ba75ee109d0461d6f7732efcb0`):**
  - `apps/vision-scan/src/server.ts`
  - `apps/vision-scan/src/server/contact-inquiry-handler.ts` (`createContactSubmitHandler`)
  - `apps/vision-scan/src/server/contact-email-branding.ts`
  - `apps/vision-scan/src/server/contact-inquiry-store.ts`
- **Event & Consent / Low-Risk Basis:** Public contact/pricing inquiry (`POST /contact/submit` or `/api-contact/submit`) with validated `Idempotency-Key`, persisted durability-first to `/api/support/inquiries` (`app = vision-scan`) before `vision-nodemailer` SMTP notification; replay does not resend. Owner-confirmed planning category (`MLR-0003`).
- **Staged Flag & Rollback Status:** **Not wired to Mailer.** No Mailer route flag, Mailer HTTP client, or Mailer dry-run exists for S2 in source.

---

## 5. Samples vs. Real Integration Boundary

- **Samples are NOT integration:** `services/mailer/samples/dotnet/SourceOutboxSample.cs` and `services/mailer/clients/typescript/samples/source-outbox.ts` in `Mailer` are reference samples only and are not wired into `Vision.Scan.BFF` or `Coefficiant`.
- **SDK packaging boundary:** `services/mailer/src/Mailer.Clients.DotNet/Mailer.Clients.DotNet.csproj` has `<IsPackable>false</IsPackable>`. `Vision.Scan.BFF` does not consume a `Mailer.Clients.DotNet` NuGet package; `AdminNotificationDeliveryAdapter.SubmitWelcomeAsync` uses a typed `HttpClient("mailer-v1")` directly against `POST /v1/messages`.
- **Simulated vs. real Mailer:** All `MLR-0108` dry-run HTTP responses came from an in-memory `WelcomeHandler` (`https://mailer.invalid`), not a live `Mailer.Api` process, PostgreSQL/SES worker, SendGrid, or DNS.

---

## 6. Concrete Gaps, Untested Conditions & Remaining Gates

1. **No live `Mailer.Api` + `Vision.Scan.BFF` end-to-end execution:** `Vision.Scan.BFF` has only been tested against an in-memory `HttpMessageHandler` (`https://mailer.invalid`), not against a running `Mailer.Api` instance. Additionally, `MLR-0102` recorded that local `sandbox-e2e.ps1` preflight fails in this environment because the pre-provisioned `mailer-test-postgres-shared` Docker container is absent.
2. **Deployed configuration & provider facts remain `Unknown`:** Active deployed `AdminNotifications:OutboundEnabled`, `AdminNotifications:WelcomeMailer`, `SenderIdentityId`, `TemplateId`/`TemplateVersion`, SendGrid account/domain/DNS alignment, callback coverage, and production volumes are not established by source inspection.
3. **S2 Vision SSR contact unintegrated:** No Mailer adapter, flag, or dry-run exists for `apps/vision-scan`.
4. **Live rollback & canary unapproved:** Config-level rollback is verified in local SQL tests (`MLR-0108`), but production canary thresholds, live rollback drill, and operator runbook remain unapproved.
5. **Preserved human gates:** `MLR-0008` (privacy/retention), `MLR-0009` (live canary/safety), `MLR-0139`/`MLR-0140` (Vision route/canary/rollback), and `MLR-0248` remain unwaived. No DNS changes, live sends, or production deployments are authorized.
