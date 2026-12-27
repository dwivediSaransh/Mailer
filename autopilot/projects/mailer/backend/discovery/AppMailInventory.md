# App mail inventory — MLR-0002

**Source-only implementation inventory — awaiting independent matching-commit review.**
Prepared `2026-12-26T03:11:14.063934+00:00`. Intended single tracked artifact, only after normal parent admission/review: `autopilot/projects/mailer/backend/discovery/AppMailInventory.md`. The existing manual discovery operator now owns MLR-0002 under claim `36dc1c7a3d4f42b982095154cc16e473` (`codex:mailer-discovery-parent-20261226`). This artifact changes no application code, schema, scheduler, provider or runtime.

## Scope, authority and evidence limits

The owner already authorized ordinary read-only common-email/source research across the personal Coefficiant and Vision repositories. No new file-by-file permission is requested. The original13 anchors and6 caller references, plus the five welcome trace references below, are evidence snapshots, not an artificial read limit. PremierRx and all unlisted/excluded repositories are out of scope. No auth stores, `.env`/runtime credentials, provider accounts, customer messages/mailboxes, production SQL, DNS, actual sends or production probes were read or invoked.

Source-only inspection identifies **three confirmed mail SURFACES**, not four independently confirmed apps. Shared Coefficiant may serve several app slugs; two Vision surfaces occupy distinct runtime/identity boundaries. Parent wording about “four apps” is not evidence of a fourth deployed or owner-confirmed runtime. Scapier is a reported source candidate only, not a fourth confirmed surface.

### Relayed owner decisions — not a direct signature

The saved owner decision pack reports these statements relayed by delivery-owner thread `6b1f61cb-8aa0-83ee-9e5e-9579a52c7062`. Faraday’s relay qualification is reported by the parent; this preparer did not independently read the original message or obtain a signed approval.

- **08:07:01IST,26December2026:** `Sentinel_f60ba03163f88191b4af94c70a075af9`, replying to `Sentinel_0c7302222c64819186afb26fcc210df0`: **“Confirm inventory; I own all three; runtime facts Unknown”.** Accountable ownership of the three listed surfaces is therefore recorded as **Saransh Dwivedi — relayed owner-confirmed**. This does not prove deployed provider-account ownership, DNS/domain control, volumes or runtime selection; those remain Unknown.
- **08:08:11IST:** `Sentinel_f564dccf29dc8191925ac7d42ac908ac`: **“The send grid provider wherever we are using needs to be replaced with the new mailer code implementation that will be deployed as core engine”.** The pack/parent qualify the target as the **common Mailer API/adapter**, not three embedded copies of the engine. This records migration direction, not a completed migration, approved recipient cohort, provider switch, canary or production deployment.

The gate was Pending at draft time. The parent subsequently recorded only the independently qualified DISCOVERY_OWNER source-fact evidence and the MLR-0002 readiness transition through the reviewed locked workflow (`mailer-mlr0002-planning-apply-receipt.json`). No other gate, backend allowlist, held operator metadata or story acceptance changed. No re-confirmation of already relayed ownership or ordinary research access is requested here.

## Confirmed source inventory — exactly three mail surfaces

| Surface / accountable owner | Source entry/event and identity | Source incumbent route/implementation options | Runtime/provider/account/domain/volume facts |
| --- | --- | --- | --- |
| **S1 Shared personal Coefficiant mail** — Saransh Dwivedi, relayed owner-confirmed | GraphQL `requestPublicEmailVerification`, `requestPublicPasswordReset`, `requestAdminPasswordReset`; service also contains admin invitation composition. Guarded GraphQL `sendAdminSupportReply` and existing support notification calls. Source symbols: A01–A05,C01–C04. Auth challenges remain owned by their existing public/admin services. Support uses conversation identity and bounded reply idempotency key. A generic mail call is not itself a qualified stable Mailer event identity. | Node/Nest `EmailDeliveryService.send`: SendGrid API first when configured; optional SMTP fallback unless the caller disables fallback; SMTP-only when selected; no configured provider throws. Public auth may pass through existing transactional delivery service, which ultimately calls the shared mail service. These are source options, not a statement about current deployment. | **Unknown:** selected deployed provider/account, sender/domain owner or DNS verification, deployed ref/template/callback versions, actual volumes/rates and delivery-event history. Source Git namespace/branding/config defaults do not establish these facts. |
| **S2 Vision Angular SSR contact notification** — Saransh Dwivedi, relayed owner-confirmed | POST `/contact/submit` or `/api-contact/submit` → existing contact handler. It validates `Idempotency-Key`, persists to approved-origin POST `/api/support/inquiries`, app `vision-scan`, and consumes a durable inquiry reference/receivedAt/replayed receipt. A replay does not resend. Source symbols: A06–A08,C05. No actual inquiry/reference/address/body was read. | SSR Node `vision-nodemailer` SMTP notification after persistence. Source host may default to SendGrid SMTP; recipient and sender are configured through existing references/branding helper. Provider acceptance is **not inbox delivery**. Failed/pending notification does not erase persisted inquiry; retry/Unknown handling must remain owned by the existing handler. | **Unknown:** deployed SMTP account/transport and ref, actual volume, sender/domain control, callback coverage and real queue-to-provider/inbox behavior. The common Mailer target is future migration direction only. |
| **S3 Vision BFF identity mail** — Saransh Dwivedi, relayed owner-confirmed | POST `/api/v1/Authentication/signup`, `/evaluation-signup`, `/verification/resend`, `/password-reset/request` call the existing tenant/user authentication service and provider-neutral `IEmailSender.SendAsync`. Verification success at POST `/api/v1/Authentication/verify` additionally stages the existing `vision.signup.welcome` transactional outbox plus `admin.notification.deliver` job, keyed logically by `welcome:{userId:N}` within the tenant. Source symbols: A09–A13,C06,W01–W05. .NET retains verification/reset token issuance, purpose, validation and tenant/user ownership. Stable future Mailer idempotency mapping is not qualified by a token value and no tokens were copied. | .NET `Program.cs` selects `SendGridEmailSender` if its dedicated API-key setting is nonempty; otherwise no-op registration. The SendGrid implementation uses POST `/v3/mail/send`. The abstraction permits fake adapters for local tests. For the staged welcome, the existing notification adapter additionally defers when `AdminNotifications:OutboundEnabled` is false and fails closed with `EmailProviderUnconfigured` for a no-op sender, preserving the outbox rather than reporting success. Source default/no-op wiring does not prove delivery or current runtime selection. | **Unknown:** active deployed selection/account, actual sender/domain/account ownership, verified region/identity, volume and callback/inbox evidence. No account/config values were queried. |

### S3 verification-success welcome — existing durable event (R1 correction)

This is an additional event inside confirmed surfaceS3, not a new app or route. At the same pinned BFF source `08ac9b46fd25afe41bc02cd013a530fb5288adaf`, C06:93–107 maps POST `/api/v1/Authentication/verify` to `AuthenticationService.VerifyAsync`; A13:731–740 stages `IVisionSignupWelcomeOutboxEnqueuer.StageWelcomeAsync` after successful verification inside its existing transaction. This differs from sending the verification link itself.

- **Stage and identity (W01:31,54–99):** existing `vision.signup.welcome` outbox and `admin.notification.deliver` background job are flushed with the verification transaction. The existing job lookup is tenant/job-type/idempotency scoped; canonical key `welcome:{userId:N}` represents one logical welcome per account. The job carries the exact outbox reference and `welcome` category. No real recipient, user ID, payload, auth token or key is included in this inventory. Logical idempotency is not a claim of exactly-once provider handoff or inbox delivery.
- **Worker and transport (W02:15,28–71; W03:995; W04:202–269):** the existing notification job handler passes persisted tenant/outbox/dispatch-claim identity to `ProcessDeliveryJobAsync`; the notification service invokes the existing delivery adapter. Welcome delivery rechecks the exact tenant/user, active/verified status and current login eligibility before calling the already-inventoried `IEmailSender` with the existing welcome template/quick-start reference. It does not invent another sender or replace .NET identity authority.
- **Disabled/unconfigured/uncertain is not success (W04:55–81,259–269,331–332):** outbound disabled returns deferred with outbox preserved; `NoopEmailSender` is rejected as `EmailProviderUnconfigured`. Transport failures/ambiguous responses return failure for the existing notification retry/evidence handling, not confirmed delivery or a blind alternate send. The selected deployed provider, account, volume, domain and actual send/inbox outcome remain **Unknown**.
- **Reference names only (W05:53–65):** this route uses the `AdminNotifications` options section, including `OutboundEnabled`, `BaseRetryDelay`, `MaxRetryDelay` and the defined `DefaultMaxAttempts` option. W01 stages the job using the existing `BackgroundJob.DefaultMaxAttempts` constant; do not assume the named option is applied at enqueue. No option/configuration values or runtime state were inspected. Existing `Email:SendGrid` names and A12 sender/no-op selection remain unchanged.

### Business event and ownership boundaries

Auth issuance/verification/reset remains in the existing app identity services; Mailer would own durable delivery acceptance/attempt/evidence only under a later reviewed integration. A challenge/token is not a substitute for a stable nonsecret logical message ID. Support conversation/reply and contact inquiry identity remain source-owned; the existing inquiry replay guard cannot be replaced with blind send retry. No global-person, email-address or tenant-only correlation is inferred across apps.

The target common Mailer interface, future templates, client adapter, idempotency mapping, feedback/callback and migration/rollback work belong to the appropriate later scoped stories. An HTTP202 can describe durable Mailer queue acceptance only, not inbox delivery. An ambiguous acceptance timeout must reuse the same logical request identity rather than automatically fall back to another SendGrid send. These target safety requirements do not claim that any existing consumer already uses Mailer.

## Configuration reference NAMES only

These names come from source definitions. No values, secret-store contents, account/list exports or recipient examples are included. Source variable names are **not** a verified vault/secret-manager reference identifier.

| Surface | Source reference names / options | Actual values/account proof |
| --- | --- | --- |
| Shared Coefficiant | `SENDGRID_API_KEY_NEW`, `SENDGRID_API_KEY`, `SENDGRID_SMTP_KEY`, `SMTP_PASS`, `SMTP_HOST`, `SMTP_PORT`, `SMTP_USER`, `SENDGRID_FROM_EMAIL`, `SMTP_FROM`; residency selectors `SENDGRID_REGION`, `SENDGRID_DATA_RESIDENCY`, `SENDGRID_EU_DATA_RESIDENCY` | Unknown / not accessed |
| Vision SSR | `SENDGRID_SMTP_KEY`, `SMTP_PASS`, `SMTP_HOST`, `SMTP_PORT`, `SMTP_USER`, `CONTACT_RECIPIENT_EMAIL`, `COEFFICIANT_SUPPORT_API_ORIGIN`; branding-helper names: `SENDGRID_FROM_EMAIL`, `VISION_SCAN_FROM_EMAIL` | Unknown / not accessed |
| BFF identity / verification-success welcome | `Email:SendGrid:ApiKey`, `Email:SendGrid:FromEmail`, `Email:SendGrid:FromName`, `Email:SendGrid:ApiBaseUrl`; dispatcher option names `AdminNotifications:OutboundEnabled`, `AdminNotifications:DefaultMaxAttempts`, `AdminNotifications:BaseRetryDelay`, `AdminNotifications:MaxRetryDelay` (W05; not runtime values) | Unknown / not accessed |

## Scope gaps and candidates — no fabricated completeness

This is the bounded verified inventory of the original13 named anchors plus6 caller references and five welcome trace references, not a claim that every app/brand/mail path in the personal repositories has been exhausted. Authorized source tracing may continue without another file-level permission request. Live volumes, incumbent account lists, DNS/domain control, provider-feedback state, suppression history and actual deployment refs remain Unknown unless separately evidenced.

**Scapier is not surfaceS4.** The owner pack reports a source candidate at abbreviated ref `efd75bf3`, with `Scapier.SaaS/src/Scapier.Infrastructure/Services/SendGridEmailSender.cs`. That report was not independently source/runtime-verified for this draft and does not establish a fourth owner-confirmed app/runtime. No Scapier code was read or changed for this inventory. Parent’s “four apps” wording remains a coverage question, not a fact to fill with a guessed consumer.

## Traceability and immutable source references

The original19 files below were reverified against their accepted immutable SHA256/Git blob pins. Five necessary welcome-route references W01–W05 were additionally read from the same immutable BFF source, for24 files total; their hashes are recorded below. No fetch, checkout, source implementation or runtime call was performed. Coefficiant source snapshot is `6ae794b71246d155a1e573c47c110202bdd26f20`; BFF source snapshot is `08ac9b46fd25afe41bc02cd013a530fb5288adaf`. These implementation refs do not assert a canonical/deployed release. Exact per-file Git blob and SHA256 data are in the companion draft metadata receipt.

| ID | Repository | Source path |
| --- | --- | --- |
| A01 | Coefficiant | `services/coefficiant-api/src/infrastructure/notifications/email-delivery.service.ts` |
| A02 | Coefficiant | `services/coefficiant-api/src/application/services/public-email-verification.service.ts` |
| A03 | Coefficiant | `services/coefficiant-api/src/application/services/public-password-reset.service.ts` |
| A04 | Coefficiant | `services/coefficiant-api/src/application/services/admin-password-reset.service.ts` |
| A05 | Coefficiant | `services/coefficiant-api/src/application/services/support.service.ts` |
| A06 | Coefficiant | `apps/vision-scan/src/server.ts` |
| A07 | Coefficiant | `apps/vision-scan/src/server/contact-inquiry-handler.ts` |
| A08 | Coefficiant | `apps/vision-scan/src/server/contact-email-branding.ts` |
| A09 | Vision.Scan.BFF | `src/Vision.Scan.Application/Abstractions/Providers/IEmailSender.cs` |
| A10 | Vision.Scan.BFF | `src/Vision.Scan.Infrastructure/Providers/SendGrid/SendGridEmailSender.cs` |
| A11 | Vision.Scan.BFF | `src/Vision.Scan.Infrastructure/Providers/SendGrid/SendGridEmailOptions.cs` |
| A12 | Vision.Scan.BFF | `src/Vision.Scan.Api/Program.cs` |
| A13 | Vision.Scan.BFF | `src/Vision.Scan.Application/Identity/AuthenticationService.cs` |
| C01 | Coefficiant | `services/coefficiant-api/src/presentation/graphql/blog/public-auth-graphql.resolver.ts` |
| C02 | Coefficiant | `services/coefficiant-api/src/presentation/graphql/admin/admin-auth.resolver.ts` |
| C03 | Coefficiant | `services/coefficiant-api/src/presentation/graphql/support/support.resolver.ts` |
| C04 | Coefficiant | `services/coefficiant-api/src/application/services/transactional-communication-delivery.service.ts` |
| C05 | Coefficiant | `apps/vision-scan/src/server/contact-inquiry-store.ts` |
| C06 | Vision.Scan.BFF | `src/Vision.Scan.Api/Modules/Identity/AuthenticationController.cs` |

### Additional immutable welcome-route pins

All five references use BFF source `08ac9b46fd25afe41bc02cd013a530fb5288adaf`; the existing A01–A13/C01–C06 rows and their accepted pins are retained unchanged.

| ID | Source path / lines | SHA256 | Git blob |
| --- | --- | --- | --- |
| W01 | `src/Vision.Scan.Infrastructure/Persistence/Repositories/Identity/VisionSignupWelcomeOutboxEnqueuer.cs`:31,54–99 | `b38355df0bcb245e72eb51b9a26388544600161002edcacc69adb7573104121a` | `ca8642d3261f4034ecc98faaceee569db86501bc` |
| W02 | `src/Vision.Scan.Application/Administration/AdminNotificationJobHandler.cs`:15,28–71 | `7cb0eb9dfe32a8ae26d67a56cc244d76d20dac407c88b2180f4d20b0aca656ed` | `ca08f8b183a6fec5439db66c6f7b6bc480c24e6e` |
| W03 | `src/Vision.Scan.Application/Administration/AdminNotificationService.cs`:995 | `c531eb9aa636960a8d2f9977230b3b74598998115cd3bdce95b3338354f14aea` | `46e4032bd4a268923bae2f6a71a7aa054282963d` |
| W04 | `src/Vision.Scan.Infrastructure/Administration/AdminNotificationDeliveryAdapter.cs`:55–81,202–269,331–332 | `b8fcb314997a0e76cdc93fe75b4a4672fb6fa326860c1e9642897386dbbd8eb0` | `d9423a93b227a06db9cd7be9ddff14db14421b8c` |
| W05 | `src/Vision.Scan.Application/Abstractions/Administration/IAdminNotificationService.cs`:53–65 | `0632db90ea33c83e49094a112ba81804295ea499faef71f46e509ab9f63a73b8` | `e6898720cc1e313273ac39f41c0752bef78409ca` |

## Completion boundary

This document maps source entry points, source transport options, accountable ownership as relayed, volume evidence as Unknown, and reference names. It does **not** complete MLR0003 candidate-specific owner/integration decisions, MLR0008 privacy/retention decisions or MLR0009 canary/stop/rollback approval. No real transport, send, schema/consumer change, gate/claim/status update, policy widening or production activation follows from this inventory.

Delivery uses the existing manual operator lane with exactly this declared artifact. Source pins and focused content checks are retained in the parent evidence; the normal diff/secret checks and scoped local commit must precede submission and independent matching-commit review. The default backend allowlist still excludes MLR-0002; it was not widened. This inventory is not a completed migration or live acceptance.
