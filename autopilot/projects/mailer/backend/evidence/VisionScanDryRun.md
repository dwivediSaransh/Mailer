# VisionScan Exclusive Route Dry-Run Evidence (MLR-0108)

**Story:** `MLR-0108` (Parent V3: `12.11`, unit 2/2).
**Artifact scope:** `autopilot/projects/mailer/backend/evidence/VisionScanDryRun.md` (single Mailer evidence artifact on `feature/mailer-core`; no Mailer source, BFF source, or ledger edits).
**Gate & authority:** `VISION_APP_REPO_MLR_0108`, authorized by `autopilot/projects/mailer/governance/decisions/local-0108-20261228.json` (SHA256 `d05508e900f3bdc21e005b9a1223714ab67d82aac3e3a4277bd7f95b44ad1741`).

---

## 1. Provenance, Inputs & Predecessors

| Reference | Role | Verified Revision / Record |
| --- | --- | --- |
| `MLR-0107` (`VisionScanEventMap.md`) | Source event (`vision.signup.welcome`), `welcome:{userId:N}` key, incumbent route & SDK mapping | Independently accepted `Done` |
| `autopilot/projects/mailer/docs/CORE_CONTRACT.md` | HTTP v1 `POST /v1/messages`, idempotency, `Unknown` quarantine & local fake-only invariants | Contract baseline |
| `autopilot/projects/mailer/governance/decisions/local-0108-20261228.json` | Exact local no-send scope, 6 BFF paths, proof hashes & BFF review receipt | `d05508e900f3bdc21e005b9a1223714ab67d82aac3e3a4277bd7f95b44ad1741` |
| `Vision.Scan.BFF` (`C:\Projects\Vision.Scan.BFF\owner-growth-planning`) | Owner-approved app checkout (`codex/hermes-owner-growth-continuation`, base `ef1d39dbd679162af49a7b7338b06ffa09056a01`) | `4d4b040dc53390be8f12c73c8ffc35e2012b39e8` |
| BFF Independent Review (`01a2ba9a-475c-7d80-b630-a449537be02f`) | Accepted exact BFF local NO SEND scope (`4/5` SQL + `1/1` corrected-case; `15/15` unit) | `4d4b040dc53390be8f12c73c8ffc35e2012b39e8` |

### Six Approved BFF Paths Inspected (Read-Only at `4d4b040dc53390be8f12c73c8ffc35e2012b39e8`)

`git diff --stat ef1d39dbd679162af49a7b7338b06ffa09056a01..4d4b040dc53390be8f12c73c8ffc35e2012b39e8` confirms only these 6 files changed (`369 insertions(+), 21 deletions(-)`):

1. `src/Vision.Scan.Application/Abstractions/Administration/IAdminNotificationService.cs` — `WelcomeMailerTemplate(SenderIdentityId, TemplateId, TemplateVersion)` and `AdminNotificationDeliverResult.MailerAcceptanceId`.
2. `src/Vision.Scan.Infrastructure/Persistence/Repositories/Identity/VisionSignupWelcomeOutboxEnqueuer.cs` — freezes `route` (`"legacy"` or `"mailer-v1"`) and `mailer` template metadata in the outbox payload at verification time; idempotency key `welcome:{userId:N}`.
3. `src/Vision.Scan.Infrastructure/Administration/AdminNotificationDeliveryAdapter.cs` — exclusive routing (`legacy` vs `mailer-v1`), fail-closed eligibility/route/purpose checks, HTTPS + `X-Api-Key` client validation, `POST /v1/messages` submission, and `WelcomeMailerUncertain` hold on ambiguous responses.
4. `src/Vision.Scan.Application/Administration/AdminNotificationService.cs` — treats `WelcomeMailerUncertain` as `DeliveryUncertain`, records `ProviderReference = deliveryResult.MailerAcceptanceId`, and logs `AdminNotification.PreviouslyAcceptedNoSend` / `AdminNotification.MailerAccepted`.
5. `tests/Vision.Scan.IntegrationTests/Identity/VisionSignupWelcomeSqlServerTests.cs` — SQL Server integration tests for idempotency, eligibility, unknown route rejection, and frozen exclusive routing.
6. `tests/Vision.Scan.IntegrationTests/Administration/AdminNotificationSqlServerTests.cs` — SQL Server integration test for uncertain handoff quarantine and 25-hour replay recovery without resending.

---

## 2. Verified Behavior (Key, Minimal Variables, Exclusive Route, Secret Safety, Recovery)

1. **Canonical Key & Correlation:**
   - `VisionSignupWelcomeOutboxEnqueuer.WelcomeKey(userId)` produces `welcome:{userId:N}` (used for both `BackgroundJob.IdempotencyKey` and HTTP `Idempotency-Key` header in `SubmitWelcomeAsync`).
   - `correlationId` in the `POST /v1/messages` JSON body is `outboxId.ToString("D")` (the outbox `Guid`).
   - `StageWelcome_is_idempotent_per_account` verifies staging twice for the same `userId` yields exactly `1` `OutboxMessage` and `1` `BackgroundJob`.

2. **Minimal Template Variables & Secret-Safe Server Config:**
   - `SubmitWelcomeAsync` sends only `variables = new { payload.QuickStartUrl }` (`https://visionscan.tech/docs/quickstart/android`), `recipients = new[] { new { address = payload.Email } }`, `senderIdentityId`, `templateId`, `templateVersion`, and `correlationId`.
   - `SubmitWelcomeAsync` requires a named `HttpClient` (`"mailer-v1"`) with `BaseAddress.Scheme == Uri.UriSchemeHttps`, a configured `X-Api-Key` default request header, and valid non-empty `WelcomeMailerTemplate` (`TemplateVersion >= 1`); otherwise it defers (`WelcomeMailerUnconfigured`) without sending.
   - `Welcome_route_is_frozen_at_verification_and_never_crosses_accounts_or_falls_back` and `Welcome_route_dispatch_holds_uncertain_handoffs_and_recovers_accepted_claims_without_resending` assert `handler.Secret` (`X-Api-Key`) never appears in `outbox.Payload`, HTTP `handler.Body`, or serialized `AdminNotificationAttemptEvidenceRow` records.

3. **Exclusive Incumbent vs. Core Route (No Cross-Account or Legacy Fallback):**
   - Route is frozen at verification time in `VisionSignupWelcomeOutboxEnqueuer.StageWelcomeAsync`: `mailer is null ? "legacy" : "mailer-v1"`.
   - `Welcome_route_is_frozen_at_verification_and_never_crosses_accounts_or_falls_back` verifies:
     - A user verified before `WelcomeMailer` is configured stays `"legacy"` even after `WelcomeMailer` is later enabled.
     - A user verified while `WelcomeMailer` is configured (`sender-1`, `welcome`, `v1`) stays `"mailer-v1"` with those frozen template values even after `WelcomeMailer` is later changed or cleared (`null`).
     - Unknown route (`"mailer-v2"` in `Welcome_route_unknown_version_never_falls_back_to_legacy`), wrong purpose (`vision.signup.welcome.other`), unverified user, foreign-tenant user, and disabled user (`WelcomeRecipientNotEligible`) all fail closed without calling the legacy sender or HTTP handler.

4. **Simulated Acceptance, Failure Recovery & 25-Hour Replay Quarantine:**
   - `AdminNotificationDeliveryAdapter.SubmitWelcomeAsync` treats HTTP `202 Accepted` with a valid `MailerReceipt` (`status == "queued"`, non-empty `MessageId`, single non-empty `RecipientIds[0]`, non-default `AcceptedAt`) as `MailerAccepted` (`MailerAcceptanceId = receipt.MessageId.ToString("D")`).
   - All other outcomes (non-202, malformed/empty receipt, `HttpRequestException`, `TimeoutException`, `OperationCanceledException`, `JsonException`, `IOException`) return `Failed(..., "WelcomeMailerUncertain", ...)` with no blind retry or legacy fallback.
   - `Welcome_route_dispatch_holds_uncertain_handoffs_and_recovers_accepted_claims_without_resending` tests 6 scenarios against local SQL Server + fake `WelcomeHandler` (`https://mailer.invalid`):
     - `accepted` and `lost-save` (SQL `AFTER UPDATE` trigger throws `51000` after `202 Accepted` is returned): recorded as `ProviderReportedSuccess` with `ProviderReference == handler.MessageId`; after advancing clock `+25h` and running a second `BackgroundJobDispatcher`, outbox reaches `Completed` with **0 additional HTTP calls** and **0 legacy sender attempts**.
     - `timeout`, `ambiguous`, `conflict` (same `welcome:{userId:N}` key with conflicting payload), and `malformed`: recorded as `DeliveryUncertain` with `ProviderReference == null`; after `+25h` and second dispatcher run, outbox reaches `DeadLettered` with **0 additional HTTP calls** and **0 legacy sender attempts**.

---

## 3. Separation of Simulated HTTP Responses vs. Live / Real Mailer Integration

- **All HTTP and email delivery in these checks is simulated.** `WelcomeHandler` is an in-process `HttpMessageHandler` bound to `https://mailer.invalid`; `CapturingEmailSender` and `ToggleableEmailSender` are in-memory test doubles; database state uses local SQL Server test fixtures (`Vision.Scan.IntegrationTests`, .NET SDK `10.0.401` in `Vision.Scan.BFF`).
- **No real Mailer instance, no real email send, no provider (SES/SendGrid/SMTP), no DNS, no real recipients, and no live configuration were exercised.**
- A `202 Accepted` (`status: "queued"`) receipt from `POST /v1/messages` represents simulated queue acceptance only and **does not establish inbox delivery**.

---

## 4. Supplied BFF Proof & Local Mailer Checks

### BFF Proof Directory (`C:\Projects\Prx.Vision.Backend\tmp\admin-takeover-20261225\mlr0108-local-1228`)

All SHA256 hashes recorded in `local-0108-20261228.json` were verified against the files on disk:

| Artifact | Exit | Verified SHA256 | Summary |
| --- | --- | --- | --- |
| `red/red.trx` | `1` | `db4172952aaa0cb78e93a7b7a26259e91f46c1b7e0ab461b61e863e7b7d278bf` | Red baseline: `Welcome_route_unknown_version_never_falls_back_to_legacy` failed on legacy fallback |
| `green/green.trx` | `1` | `574b5921b082b6c9873739b8600ff7a00bc0a921572a7b1864554aed273d258c` | `4/5` passed (`Welcome_route_is_frozen...` failed initial run because materialized user lacked `AttachClock`) |
| `retry/retry.trx` | `0` | `11bb94bd91e365a61cd375aeae4b7f008caa32472e1f41ab4be9126c2204d83c` | `1/1` passed (`Welcome_route_is_frozen_at_verification_and_never_crosses_accounts_or_falls_back`) after `AttachClock` fix |
| `unit/unit.trx` | `0` | `0893386bc62cdab0b6e3f392225ac3c706b453cfee92548941da2adeda3dc274` | `15/15` passed (`AdminNotificationDeliveryAdapterTests`, `AdminNotificationServiceTests`) |
| `backlog.log` | `0` | `8bb7bee030c314bb6bae08ad28b5bce199a48a881df1e6636a6a61a5a82655a7` | `eng/verify-backlog.ps1` passed |
| `whitespace.log` | `0` | `e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855` | `dotnet format whitespace ... --verify-no-changes` passed (exit `0`) |
| `scan.log` | `0` | `fb5aaed66adcdb64d6078a74bdfd12fb65464072f66e511376282982dce0b9e9` | `gitleaks git --staged --redact` passed (exit `0`) |

### Local Mailer Repo Commands & Results

- `dotnet --list-sdks` -> exit `0` (`11.0.101 [C:\Program Files\dotnet\sdk]`).
- `git diff --stat ef1d39dbd679162af49a7b7338b06ffa09056a01..4d4b040dc53390be8f12c73c8ffc35e2012b39e8` in `C:/Projects/Vision.Scan.BFF/owner-growth-planning` -> exit `0` (verified exact 6 approved paths).
- `git diff --check -- autopilot/projects/mailer/backend/evidence/VisionScanDryRun.md` -> exit `0` (verified after final edit).
- `C:/Users/DELL/.cache/coefficiant/gitleaks/8.30.1/gitleaks.exe git --staged --redact --no-banner .` -> exit `0` (staged secret scan on `VisionScanDryRun.md` after staging).
- `python -B "C:/Projects/Mailer-Automation/autopilot/mailer_external.py" --compact check --deep` -> run against Mailer repo prior to commit/submit.

---

## 5. Explicit Untested Conditions & Remaining Gates

1. **No live Mailer HTTP server or provider:** The BFF dry-run used an in-memory `HttpMessageHandler` (`https://mailer.invalid`), not a running `Mailer.Api` process, PostgreSQL/SES worker, SendGrid, or SMTP relay.
2. **Not a full-suite rerun:** BFF test evidence covers targeted SQL integration (`4/5` + `1/1` corrected-case rerun) and unit (`15/15`) filters, not the entire `Vision.Scan.BFF` solution test suite.
3. **SDK packaging unverified in BFF:** As noted in `MLR-0107`, `Mailer.Clients.DotNet` (`IsPackable=false`) is not consumed as a `.nupkg` in `Vision.Scan.BFF`; the BFF adapter uses a typed `HttpClient` (`"mailer-v1"`) directly against `POST /v1/messages`.
4. **Pending gates preserved:** `MLR-0008` (privacy/retention), `MLR-0009` (live canary/safety), `MLR-0139`/`MLR-0140` (Vision route/canary/rollback), and `MLR-0248` remain unwaived. No live send, push, merge, or deploy is authorized.
