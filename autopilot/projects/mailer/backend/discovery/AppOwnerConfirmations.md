# App owner confirmations — source-only migration candidates

**MLR-0003 source-planning artifact.** Sole owned artifact: `autopilot/projects/mailer/backend/discovery/AppOwnerConfirmations.md`. Implemented under the retained parent owner `codex:mailer-discovery-parent-20261226`, claim `0727a38cf399486dae9d2984b3594805`; status at implementation is In Progress. The independently Done MLR0002 inventory is pinned at Mailer `2d4dc3f61520ed6845e6d2e53f3970addf680115`. This document records the actual owner-confirmed planning choices and source facts; exact commit/submission and independent matching-source acceptance remain separate. It grants no migration activation or parent acceptance.

## Criterion and decision provenance

Actual MLR0003 AC1: “Confirm per-brand low-risk workflows, app runtime and source event IDs; record owner confirmations and unknowns, no invented approvals.” The brief's parent boundary also requires provider, volume, event type, criticality, owners, templates, callbacks and secret references. Unknown facts are recorded below; source runtime is distinguished from deployed runtime.

Saransh Dwivedi is accountable owner of the three mail surfaces **as relayed** by the existing delivery-owner thread `6b1f61cb-8aa0-83ee-9e5e-9579a52c7062`:

- 2026-12-26 08:07:01 IST, `Sentinel_f60ba03163f88191b4af94c70a075af9`, reply to `Sentinel_0c7302222c64819186afb26fcc210df0`: “Confirm inventory; I own all three; runtime facts Unknown”. This confirms accountable ownership/inventory, including explicit Unknown runtime facts.
- 2026-12-26 08:08:11 IST, `Sentinel_f564dccf29dc8191925ac7d42ac908ac`: “The send grid provider wherever we are using needs to be replaced with the new mailer code implementation that will be deployed as core engine”. The recorded target interpretation is a common Mailer API with server-side app adapters, not an engine embedded separately in each application.

- 2026-12-26 **09:19:51 IST**, `Sentinel_72a51bd850b481918b7e6e52cac57fc5`, replying to `Sentinel_ad343555e0548191ba9ed1f6e6cab6d6`: **“Plan Shared non-security notices, Vision contact alerts and post-verification welcome emails”.** This is the authentic owner choice as relayed by the existing coordinator: all three source-planning candidate categories are confirmed. It resolves the earlier missing per-brand planning choice; it does not approve live routing, recipients, a provider switch, a first pilot, retention or safety decisions.

Evidence is the saved parent/user relay and independent relay qualification, not an independently retrieved original transcript or a direct signature. No further ownership, target-direction, source-read or planning-choice question is pending in this artifact. The 09:19:51 reply selects the three planning categories; technical risk, actual deployed runtime/account/domain/volume and future migration qualification remain explicitly distinct. Parent's recorded admission receipt is `mlr0003-actual-owner-choice-admission.json`, SHA256 `9dfa2c237ac037547c47a76def803ed906b048ec4bc8f7ed46c791f0ee3e6184`; its provenance is relayed and its `independentAcceptance` is false.

## Owner-confirmed planning candidates and source facts

These are three confirmed surfaces, not four confirmed apps. Symbols A01–A13/C01–C06/W01–W05 refer to corrected AppMailInventory at the pinned Mailer revision above. Exact 27 immutable source/contract pins are recorded in this artifact below. Runtime here means source implementation platform unless explicitly stated otherwise.

| Surface / accountable owner | Existing source event and identity | Runtime, incumbent source route and contracts | Confirmed planning selection / remaining migration boundary |
| --- | --- | --- | --- |
| S1 Shared Coefficiant; Saransh Dwivedi, relayed | Guarded `sendAdminSupportReply` / support notification, conversation identity plus bounded caller idempotency key (A05,C03). Verification/reset intents are `auth.email_verification` / `auth.password_reset` (A02–A04,C01–C02,C04); intent names are categories, not immutable event-instance IDs. Admin invitation also exists; no invitation ID invented. | Node/Nest server; A01 `EmailDeliveryService.send`: configured SendGrid API, optional SMTP fallback where allowed, SMTP-only option, otherwise error. Current deployed route/runtime/ref and per-brand/app-slug usage are Unknown. | **Owner-confirmed source-planning category: Shared non-security notices.** The guarded support-notice path is a source-proven example to assess within that category, not blanket approval of every support payload or app slug. Support may contain sensitive content; exact brand/event classification, privacy, template and source-event-to-Mailer namespace/key binding remain required before adoption. Verification/reset/OTP and security-sensitive invitation migration are excluded from this non-security planning subset. |
| S2 Vision Angular SSR contact; Saransh Dwivedi, relayed | POST `/contact/submit` or `/api-contact/submit`; validated `Idempotency-Key`; persisted support inquiry reference, `receivedAt` and `replayed`; replay does not resend. Persistence is POST `/api/support/inquiries`, app `vision-scan` (A06–A08,C05). No real inquiry/reference read. | Node Angular SSR; SMTP `vision-nodemailer` after persistence; source may use SendGrid SMTP. Provider acceptance is not inbox delivery. Source branding/config selection does not prove actual sender/domain authority. Deployed runtime/ref/provider Unknown. | **Owner-confirmed source-planning category: Vision contact alerts.** Existing inquiry persistence, replay handling and ownership are retained. Content/recipient/privacy and immutable source-key/inquiry-to-Mailer namespace binding remain required before adoption. The owner reply does not select this as the first live route or authorize a canary; no event ID is fabricated. |
| S3 Vision BFF identity; Saransh Dwivedi, relayed | POST `/api/v1/Authentication/verify` success stages `vision.signup.welcome` and `admin.notification.deliver` in the verification transaction; tenant/job-type logical key `welcome:{userId:N}`; job carries exact outbox reference (A13,C06,W01–W05). Signup/evaluation-signup/resend/password-reset mail also exists; verification/reset token is not a migration event ID. | ASP.NET/.NET, provider-neutral `IEmailSender`; Program selects configured SendGrid or no-op (A09–A12). Welcome worker/service/adapter retain exact tenant/account eligibility and outbox; outbound disabled defers and no-op fails `EmailProviderUnconfigured`. Deployed runtime/provider/account Unknown. | **Owner-confirmed source-planning category: post-verification welcome emails.** This is the existing welcome after verification success, distinct from the verification link. Do not move token issuance/verification into Mailer or change the verification transaction. Durable handoff, response mapping and replay proof remain required; this source-planning choice is not approval to migrate or run a live pilot. |

**Engineering sequencing proposal only:** assess Vision contact alerts first because persistence/replay boundaries are already explicit in source. This is not an owner-confirmed first route, live pilot, recipient/cohort, rate or cutover decision; existing migration stories retain those gates.

## Source contracts and target boundary

The common server-side target is Mailer HTTP `POST /v1/messages`, scoped server credential plus `Idempotency-Key`, using sender identity, recipients, immutable template/version, validated variables, optional expiry and bounded correlation (M01–M03). This records source contracts, not an existing deployed endpoint, adapter integration or route approval. Runtime credential values are not read. Namespace/key binding from each app event, template registration/version, tenant/app scope and returned Mailer IDs must be qualified in the existing app migration stories before adoption. Do not derive durable idempotency from an auth token or a mutable recipient field.

A 202 is durable queue acceptance, not provider or inbox delivery. Retry an ambiguous client intake result with the same key; never create a new logical send or invoke alternate SendGrid blindly. Transport Unknown remains quarantined under existing semantics. Identity/challenge issuance remains in each app. Source code permits multiple incumbent transport choices; it does not prove which is deployed.

## Required inventory fields and unknowns

| Field | Current source fact / explicit unknown |
| --- | --- |
| Accountable owner / confirmed target | Three-surface ownership, common Mailer API direction and the three named source-planning workflow categories are confirmed by the dated relays above. No direct signature or broader live/pilot approval is claimed. |
| Criticality and exclusions | Owner-selected source-planning categories are Shared non-security notices, Vision contact alerts and post-verification welcome. Detailed risk/criticality classification remains engineering assessment; support/contact may contain personal data. Verification/reset/OTP, marketing, attachments and raw MIME are excluded from the initial proposed subset; admin invitation requires explicit security classification. No owner first-route priority or per-brand risk rating is fabricated. |
| Templates / callbacks | Existing app composition/branding and welcome template/quick-start references remain app-owned source facts (A02–A08,A13,W04). Approved Mailer template IDs/versions, production callback coverage/correlation and late-feedback parity are Unknown; no template or callback is asserted deployed. |
| Provider, account, region, domain and volume | Active deployed provider/account, sender/domain ownership or alignment, quotas, region, historical/current volumes/rates and inbox outcomes are Unknown. No provider/account/list/recipient access occurred. |
| Secret/config references only | S1 names: `SENDGRID_API_KEY_NEW`, `SENDGRID_API_KEY`, `SENDGRID_SMTP_KEY`, `SMTP_PASS`, `SMTP_HOST`, `SMTP_PORT`, `SMTP_USER`, `SENDGRID_FROM_EMAIL`, `SMTP_FROM`, `SENDGRID_REGION`, `SENDGRID_DATA_RESIDENCY`, `SENDGRID_EU_DATA_RESIDENCY`. S2 additionally `CONTACT_RECIPIENT_EMAIL`, `COEFFICIANT_SUPPORT_API_ORIGIN`, `VISION_SCAN_FROM_EMAIL`. S3 `Email:SendGrid:ApiKey`, `FromEmail`, `FromName`, `ApiBaseUrl`; `AdminNotifications:OutboundEnabled`, `DefaultMaxAttempts`, `BaseRetryDelay`, `MaxRetryDelay`. These are source names only, not values or deployed settings. Welcome enqueue uses `BackgroundJob.DefaultMaxAttempts`, not proof that the similarly named option controls enqueue. |
| Source-event completeness | Listed selectors and durable source identities are source-proven; actual event instances were not accessed. Unmapped per-brand events, deployed producer versions and exact common-API idempotency namespaces remain Unknown. This is bounded research, not exhaustive app coverage. |

Scapier is only a reported source candidate, not a fourth owner-confirmed surface or admitted consumer. Its existing MLR0142/0143 sequence must verify applicability/source/runtime/ownership independently; no Scapier research or approval is inferred here. PremierRx and excluded organization repositories remain excluded.

## Existing migration sequence and rollback holds

Reuse the existing stories; create no new migration plan ID:

- MLR0002 independently Done → this MLR0003 exact artifact/independent review → MLR0008 data/privacy → MLR0009 safety. This planning artifact supplies no retention duration, legal/privacy acceptance or live recipient decision.
- Existing MLR0137 capability evidence and MLR0138 first-live dossier retain their real prerequisites. Vision MLR0139 owns explicit event/cohort/rate/source flag/rollback approval; MLR0140 owns actual canary/rollback proof. Neither is satisfied by generic target direction.
- MLR0141 owns reusable app onboarding; MLR0144/0145 own Coefficiant plan/canary. MLR0142/0143 remain conditional Scapier work. MLR0186/0187 retain controlled security-mail policy/decision; do not bring OTP/reset/verification migration into initial discovery.
- Before any future route: establish consent/suppression parity and approved scoped identity/templates; verify provider/sender capability and privacy/cohort evidence. Preserve late incumbent callbacks and existing suppression; no opt-out revival or automatic global migration.
- Move only future new or provably unsent work under an exclusive reviewed route. Pause/drain/reconcile and preserve idempotency/accepted/Unknown evidence. Rollback must not dual-send or resend accepted/ambiguous work. Keep operational incumbent capability until separately approved retirement; no provider key revocation, DNS change, runbook switch or consumer modification follows from this planning artifact.

## Source-planning completion and retained holds

The authentic09:19:51 owner reply resolves the earlier missing planning choice for all three categories. This artifact records the owner, source runtime, actual source selectors/durable identity where present, incumbent options, templates/callback boundaries, reference names and Unknowns against the original AC. It does not invent a deployed source-event instance, app count, stable Mailer mapping, provider volume or delivery evidence. Missing deployed facts remain Unknown, consistent with the08:07 owner reply.

MLR0003 is implemented under the existing parent-retained claim; the parent owns exact scoped commit/submission. Independent matching-source review is required before Done and parent acceptance. No 0008 privacy/retention or 0009 safety acceptance is implied. Vision contact first remains the engineering proposal above. No extra source-read or owner-choice question is created here.

**Separate MLR0248 hold:** specific card `Sentinel_cebb6171b5fc8191a90e5a0911e4f16a` remains pending as last reported. The09:19:51 planning reply answers a different card and is not a116-ID exception, policy/admission/fixture-regression approval or override. No claim, ledger, gate, policy, index, provider or source implementation outside this single document is changed by writing it.

## Immutable source and contract pins

Each file was re-read from its exact Git object and matched by raw SHA256 and Git blob, not inferred from current branch labels or deployed folder names. These are implementation source references, not production provenance.

- Coefficiant A01–A08/C01–C05: `6ae794b71246d155a1e573c47c110202bdd26f20`.
- Vision.Scan.BFF A09–A13/C06/W01–W05: `08ac9b46fd25afe41bc02cd013a530fb5288adaf`.
- Mailer M01–M03: `2d4dc3f61520ed6845e6d2e53f3970addf680115`.
- Accepted predecessor: `autopilot/projects/mailer/backend/discovery/AppMailInventory.md` at Mailer2d4dc3f above; working artifact SHA256 `1c2cbff8fe5156e23119d12128cff15ffdf144f280e019da57868535637a2005`.

| ID | Repository / exact source path | SHA256 | Git blob |
| --- | --- | --- | --- |
| A01 | Coefficiant / `services/coefficiant-api/src/infrastructure/notifications/email-delivery.service.ts` | `a23eda4a772b73b92e501df6def8a18c90d7bc2ef997a9f39af18dc770359b05` | `37a41539777afd9f146f270178448e1cbee4796e` |
| A02 | Coefficiant / `services/coefficiant-api/src/application/services/public-email-verification.service.ts` | `2aa10c99ae5085f3080de6e6fb7f93c793c4276efbb47e43cecf614c5bbd9fb1` | `30cec44c581c9d20ea836994bb66c4a8fd2e1ce8` |
| A03 | Coefficiant / `services/coefficiant-api/src/application/services/public-password-reset.service.ts` | `b3b209e22d313ae6c9b6498650860a2f0f7f7b0139830dfc7f693b146272afe4` | `ee8eec772c83e4f4c360a4a0249a57ce0a535392` |
| A04 | Coefficiant / `services/coefficiant-api/src/application/services/admin-password-reset.service.ts` | `d9a44c82c02fcc999e407fc6cbcf9d72468d161509e89181cba8d2b2e2941cc0` | `7f654fe517bd35aec566fbc3ccd41861a02e157b` |
| A05 | Coefficiant / `services/coefficiant-api/src/application/services/support.service.ts` | `f7166363db7ca41a704d66c09b185b8bd0f0b7125fc10a363b8eec55cefbd4e2` | `3cc7a5e5fdad526a917de196322428a410fef919` |
| A06 | Coefficiant / `apps/vision-scan/src/server.ts` | `8323559e14c4e35fc994beef9b7af71e7cd1c2cdfbb4a9b1fe6d40c81b72f3a3` | `485f15cc13baa64faf792ff6fd8a7ae8d867053d` |
| A07 | Coefficiant / `apps/vision-scan/src/server/contact-inquiry-handler.ts` | `3716221533f80daa927b2a137560c9f1168e62af1924056dc85fd2bc67cea81d` | `16da23f7d53513570bec61365b70a9bbb34ead53` |
| A08 | Coefficiant / `apps/vision-scan/src/server/contact-email-branding.ts` | `2bdb5f78a096abd18cf02232147f7b5d74cba4b152261a99e0735bfebe1e63e2` | `3225d254ecddb6b85dc5bbd36e09dce76c1035ae` |
| A09 | Vision.Scan.BFF / `src/Vision.Scan.Application/Abstractions/Providers/IEmailSender.cs` | `2af374d944f71c089ce5a3b52ad693efdaefc8f6147332075b2d8b2b7d5d8a7c` | `f96a848e8328320aa2c75aaba64895b406a2cce9` |
| A10 | Vision.Scan.BFF / `src/Vision.Scan.Infrastructure/Providers/SendGrid/SendGridEmailSender.cs` | `9c94a910a415404f13e556d489dfa28a389915d8840f3574485438ad95c861df` | `c1c55b9c1bf5476d26ac8f6a25546ce87bda140a` |
| A11 | Vision.Scan.BFF / `src/Vision.Scan.Infrastructure/Providers/SendGrid/SendGridEmailOptions.cs` | `f03c352053391dd2e0f94bef292103bae54475138f65ac9f10043cf02f5433e8` | `4c6215f0adc8ed7c0414b2181998877cde64d9b7` |
| A12 | Vision.Scan.BFF / `src/Vision.Scan.Api/Program.cs` | `b9b57a669eeb10789a0293e5f559f446ccf5bd50b918342959336fdcd0562252` | `ce5df217419da2ab9b171543f90c2bb8aa1d3184` |
| A13 | Vision.Scan.BFF / `src/Vision.Scan.Application/Identity/AuthenticationService.cs` | `7b98eac1816f79db68c770c64f96511edf62663376fd63477f5fa5f61de31278` | `d9f0cc1512d29750480d197a5faa92c9323d17b6` |
| C01 | Coefficiant / `services/coefficiant-api/src/presentation/graphql/blog/public-auth-graphql.resolver.ts` | `606db8cc8b7adc0f2b933c36de61f0aa2c73719e0d5390db111794c1a9ec358e` | `5c377c9c18e9b797247ffc79df431a6997f3e4b7` |
| C02 | Coefficiant / `services/coefficiant-api/src/presentation/graphql/admin/admin-auth.resolver.ts` | `6f5ef2bfbfe8dc6952528649015a894fec4d58fca9302f43f1ed09efb7619688` | `1e5d50248197462889e5c8be553a7da525c00577` |
| C03 | Coefficiant / `services/coefficiant-api/src/presentation/graphql/support/support.resolver.ts` | `841759d334274041ff9fa950161d1621579996ef5d303bed64fd8af8593afc34` | `f77de35b58573aa63e9470c3706d7eff026d9553` |
| C04 | Coefficiant / `services/coefficiant-api/src/application/services/transactional-communication-delivery.service.ts` | `079b50745cca5b2db70bbde9f3be895139c6d535232d895ce7f71121285d0370` | `50f7a502542111e2c947f83d944f7151dd4bdc62` |
| C05 | Coefficiant / `apps/vision-scan/src/server/contact-inquiry-store.ts` | `ec7587e5479a1dad5d974de26d303721c98ffc1ec9c21f865fa2ba12528512f1` | `8abd727db6bb2b9e8f0204ad2d307ca499fff1f0` |
| C06 | Vision.Scan.BFF / `src/Vision.Scan.Api/Modules/Identity/AuthenticationController.cs` | `68f2751169c0e6ff9ec91b549a05d9e427f25abae578769b713ad05579bb075f` | `ac397fdc4bc8dbcd0b67ca4055e5d25bbe10122c` |
| W01 | Vision.Scan.BFF / `src/Vision.Scan.Infrastructure/Persistence/Repositories/Identity/VisionSignupWelcomeOutboxEnqueuer.cs` | `b38355df0bcb245e72eb51b9a26388544600161002edcacc69adb7573104121a` | `ca8642d3261f4034ecc98faaceee569db86501bc` |
| W02 | Vision.Scan.BFF / `src/Vision.Scan.Application/Administration/AdminNotificationJobHandler.cs` | `7cb0eb9dfe32a8ae26d67a56cc244d76d20dac407c88b2180f4d20b0aca656ed` | `ca08f8b183a6fec5439db66c6f7b6bc480c24e6e` |
| W03 | Vision.Scan.BFF / `src/Vision.Scan.Application/Administration/AdminNotificationService.cs` | `c531eb9aa636960a8d2f9977230b3b74598998115cd3bdce95b3338354f14aea` | `46e4032bd4a268923bae2f6a71a7aa054282963d` |
| W04 | Vision.Scan.BFF / `src/Vision.Scan.Infrastructure/Administration/AdminNotificationDeliveryAdapter.cs` | `b8fcb314997a0e76cdc93fe75b4a4672fb6fa326860c1e9642897386dbbd8eb0` | `d9423a93b227a06db9cd7be9ddff14db14421b8c` |
| W05 | Vision.Scan.BFF / `src/Vision.Scan.Application/Abstractions/Administration/IAdminNotificationService.cs` | `0632db90ea33c83e49094a112ba81804295ea499faef71f46e509ab9f63a73b8` | `e6898720cc1e313273ac39f41c0752bef78409ca` |
| M01 | Mailer / `services/mailer/src/Mailer.Contracts/MessageContracts.cs` | `b9f2e2e3b5e6dff365f7672a6bd9521c12cb4f899b0ba3a9e5c9bb9244e549ed` | `6b6fa02b36e1065b18913ef9bb54bd24ecf2c76a` |
| M02 | Mailer / `autopilot/projects/mailer/docs/CORE_CONTRACT.md` | `317434d3a0a08faab40645b7b3a5bcf9dc4746719e9573d076ccdb304ede72b2` | `4ed912325c363f9328e38fdf90cc70f1cda136f0` |
| M03 | Mailer / `autopilot/projects/mailer/docs/API_CONTRACT.md` | `faae8102bba2230edff802cd66a5db3d4c5abeadd909e6cfc2ea6b701e570cda` | `f4fb86ea9a27c77860b6685af20f42d119c456e7` |
