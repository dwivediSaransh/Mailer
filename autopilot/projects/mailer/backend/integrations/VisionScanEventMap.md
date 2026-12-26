# VisionScan Source Event to Mailer Server SDK Map

**Story:** `MLR-0107` (Parent V3: `12.11`, unit 1/2).
**Artifact scope:** `autopilot/projects/mailer/backend/integrations/VisionScanEventMap.md` (single source-only mapping artifact; no consumer, SDK, or backend source edits).
**Gate & authority:** `VISION_APP_REPO_MLR_0107`, authorized by `autopilot/projects/mailer/governance/decisions/local-0107-0155-20261226.json` (`Sentinel_42d4916d280c81918cb812c3a7b0a66f`, replying to `4d632b5ca96081919ccf92106ddb0497`, 2026-12-26T17:26:18+05:30).

---

## 1. Decision & Predecessor Provenance

| Reference | Role | Verified Revision / Record |
| --- | --- | --- |
| `MLR-0003` (`AppOwnerConfirmations.md`) | Source-planning ownership & S3 Vision BFF identity facts | Done; `99031692c7e73438b4fc99e83fb9f15a933803f3` |
| `MLR-0090` (`MailerClientExtensions.cs`, `samples/dotnet/README.md`, `DotNetClientDiTests.cs`) | Typed .NET server SDK DI composition & sample | Done; `51c243c59979e41e91c967a25df26b492aa9add4` |
| `MLR-0102` (`SandboxRelease.md`, `sandbox-e2e.ps1`) | Repeatable local sandbox smoke command | Done; `01c583e24ab91bcd2da2cf5e090f3116c27a87b1` |
| `autopilot/projects/mailer/docs/CORE_CONTRACT.md` | HTTP v1 `/v1/messages` & worker invariants | `317434d3a0a08faab40645b7b3a5bcf9dc4746719e9573d076ccdb304ede72b2` (SHA256 pinned in `AppOwnerConfirmations.md`) |
| `autopilot/projects/mailer/governance/decisions/local-0107-0155-20261226.json` | Exact local-only source-map authorization | `Sentinel_42d4916d280c81918cb812c3a7b0a66f` |

All other gates remain unchanged: `MLR-0008` (retention/privacy), `MLR-0009` (live canary/safety), `MLR-0139`/`MLR-0140` (Vision route/canary/rollback), and `MLR-0248` remain pending. This document grants no live takeover, live send, owner canary approval, or privacy approval.

---

## 2. Approved VisionScan Source Repository, Runtime, Event ID & Incumbent Route

Pinned `Vision.Scan.BFF` (`C:/Projects/Prx.Vision.Backend`) source commit from `MLR-0003`: `08ac9b46fd25afe41bc02cd013a530fb5288adaf` (local checkout HEAD observed at `28eaae89c0807aa5c0a925a3d1163f732c2d15a4`).

### Confirmed Source Paths (from `MLR-0003` immutable pins)

| Pin | Repository / Exact Source Path | Purpose |
| --- | --- | --- |
| `C06` | `Vision.Scan.BFF` / `src/Vision.Scan.Api/Modules/Identity/AuthenticationController.cs` | `POST /api/v1/Authentication/verify` entry point |
| `A13` | `Vision.Scan.BFF` / `src/Vision.Scan.Application/Identity/AuthenticationService.cs` | Verification transaction orchestration |
| `W01` | `Vision.Scan.BFF` / `src/Vision.Scan.Infrastructure/Persistence/Repositories/Identity/VisionSignupWelcomeOutboxEnqueuer.cs` | Stages `vision.signup.welcome` outbox row + `admin.notification.deliver` job in the verification EF Core transaction |
| `W02` | `Vision.Scan.BFF` / `src/Vision.Scan.Application/Administration/AdminNotificationJobHandler.cs` | Dispatches `admin.notification.deliver` background job |
| `W03` | `Vision.Scan.BFF` / `src/Vision.Scan.Application/Administration/AdminNotificationService.cs` | Notification service boundary |
| `W04` | `Vision.Scan.BFF` / `src/Vision.Scan.Infrastructure/Administration/AdminNotificationDeliveryAdapter.cs` | Delivery adapter checking `AdminNotifications:OutboundEnabled` before calling `IEmailSender` |
| `W05` | `Vision.Scan.BFF` / `src/Vision.Scan.Application/Abstractions/Administration/IAdminNotificationService.cs` | Notification service abstraction |
| `A09` | `Vision.Scan.BFF` / `src/Vision.Scan.Application/Abstractions/Providers/IEmailSender.cs` | Provider-neutral email sender port |
| `A10` | `Vision.Scan.BFF` / `src/Vision.Scan.Infrastructure/Providers/SendGrid/SendGridEmailSender.cs` | Incumbent SendGrid transport implementation |
| `A11` | `Vision.Scan.BFF` / `src/Vision.Scan.Infrastructure/Providers/SendGrid/SendGridEmailOptions.cs` | `Email:SendGrid:*` configuration options |
| `A12` | `Vision.Scan.BFF` / `src/Vision.Scan.Api/Program.cs` | Composition root selecting configured SendGrid or no-op (`EmailProviderUnconfigured`) |

### Source Event, Canonical Outbox Identity & Incumbent Route

- **Source event ID (`WelcomeMessageType`):** `vision.signup.welcome`
- **Canonical server-owned outbox/idempotency identity:** `welcome:{userId:N}` (staged alongside `admin.notification.deliver` in the `POST /api/v1/Authentication/verify` transaction; carries exact outbox reference and `QuickStartUrl = "https://visionscan.tech/docs/quickstart/android"`).
- **Incumbent source route:** `AuthenticationController.Verify` -> `AuthenticationService` -> `VisionSignupWelcomeOutboxEnqueuer.StageWelcomeAsync(...)` -> `AdminNotificationJobHandler` -> `AdminNotificationDeliveryAdapter.DeliverAsync(...)` (defers if `AdminNotifications:OutboundEnabled` is false) -> `IEmailSender` -> `SendGridEmailSender` (or no-op failing `EmailProviderUnconfigured` in `Program.cs`).
- **Source runtime vs. deployed unknowns:**
  - **Source runtime:** ASP.NET Core / .NET (`Vision.Scan.BFF` C# solution; Mailer SDK targets `net10.0`).
  - **Deployed runtime / provider / configuration:** **Unknown.** Active deployed host/runtime, active SendGrid account/region/domain alignment, `OutboundEnabled` state, template IDs/versions, callback coverage, and production volumes are not established by source inspection and remain `Unknown`.

---

## 3. Server SDK Mapping & Artifact Qualification

### Local SDK Artifact Inspection

- **Typed .NET client project:** `services/mailer/src/Mailer.Clients.DotNet/Mailer.Clients.DotNet.csproj` (`TargetFramework`: `net10.0`, `<IsPackable>false</IsPackable>`, references `../Mailer.Contracts/Mailer.Contracts.csproj`).
- **NuGet package status:** **No `.nupkg` exists for `Mailer.Clients.DotNet`** because `IsPackable` is `false`.
- **Locally present build artifacts (unqualified local Debug builds, not published/qualified consumer packages):**
  - `services/mailer/src/Mailer.Clients.DotNet/bin/Debug/net10.0/Mailer.Clients.DotNet.dll` (20,480 bytes, SHA256 `72D587809D3482453E6C8BDE5F441BC2C3A38299EF1699B541BBD3830EC595FF`)
  - `services/mailer/src/Mailer.Contracts/bin/Debug/Mailer.Contracts.1.0.0.nupkg` (SHA256 `32A6459CD8D1BC4325ED34FF91CF6778CDC2AEFD2CFA9F10ACF7831CED220256`)
- **Limitation:** Source/signature and local Debug binary inspection do not constitute an installed or packed `Mailer.Clients.DotNet` NuGet package. Making `Mailer.Clients.DotNet` packable or referencing it from `Vision.Scan.BFF` requires a separately scoped story.
- **TypeScript SDK boundary (`@mailer/sdk`):** `services/mailer/clients/typescript/package.json` exports only `./dist/contracts.js` and `./dist/contracts.d.ts` (`exports["."]`). Source-relative `client.ts` tests do not establish a public `MailerClient` export. Never import C# assemblies into Angular or invent a `@mailer/sdk` `MailerClient` import.

### Exact .NET Server SDK Signatures

From `services/mailer/src/Mailer.Clients.DotNet/MailerClientExtensions.cs`, `MailerClient.cs`, and `services/mailer/src/Mailer.Contracts/MessageContracts.cs`:

- **Composition factory:**
  - `MailerClientExtensions.Create(MailerClientOptions options)` -> `MailerClient`
  - `MailerClientOptions`: `BaseUrl` (`string`), `ApiKey` (`string`), `Timeout` (`TimeSpan?`, default 30s), `Handler` (`HttpMessageHandler?`, null in production hosts). Throws `ArgumentException` if `BaseUrl` or `ApiKey` is null/empty/whitespace.
- **Submission & status:**
  - `Task<MessageAcceptedDto> MailerClient.SubmitAsync(MessageIntakeDto request, string idempotencyKey, CancellationToken cancellationToken = default)` -> `POST /v1/messages` with `X-Api-Key` and `Idempotency-Key` headers.
  - `MessageIntakeDto`: `SenderIdentityId`, `Recipients` (`IList<MessageRecipientDto>`), `TemplateId`, `TemplateVersion` (`int`), `Variables` (`IReadOnlyDictionary<string, string>`), `ExpiresAt` (`DateTimeOffset?`), `CorrelationId` (`string?`).
  - `MessageAcceptedDto`: `MessageId`, `Status`, `RecipientIds`, `AcceptedAt`.

### Field & Semantics Mapping (`vision.signup.welcome` -> `POST /v1/messages`)

| Source Fact (`Vision.Scan.BFF`) | Mailer SDK / Contract Target | Semantics & Constraints |
| --- | --- | --- |
| Server-configured Mailer origin & API key | `MailerClientOptions.BaseUrl`, `MailerClientOptions.ApiKey` | Server-injected via host configuration / secret store at composition time (`MailerClientExtensions.Create`). Never embedded in library, query string, or client/Angular code. |
| Canonical outbox key `welcome:{userId:N}` | `idempotencyKey` parameter (`Idempotency-Key` header) | Stable per-account logical identity. Never derived from auth/verification token or mutable recipient address. Reuse exact key on timeout (`MailerClientException.IsTimeout`) or `503`; changed payload with same key returns `409`. |
| Verified user email (staged in outbox) | `MessageIntakeDto.Recipients` (`[new MessageRecipientDto { Address = email }]`) | Use `.invalid` fixtures in local tests; never real recipients locally. |
| Approved Mailer sender identity | `MessageIntakeDto.SenderIdentityId` | **Unknown** in source; must be provisioned/qualified in Mailer before live wiring. |
| Approved welcome template & version | `MessageIntakeDto.TemplateId`, `MessageIntakeDto.TemplateVersion` | **Unknown** in Mailer; must be registered/immutable before live wiring. |
| `QuickStartUrl`, `userId`, `occurredAtUtc` | `MessageIntakeDto.Variables` (validated template variables) | No secrets, SDK keys, or verification tokens in variables. |
| Outbox / job correlation (`correlationId`, outbox ref) | `MessageIntakeDto.CorrelationId` | Bounded opaque client reference; never a provider ID. |
| `CancellationToken` & `Timeout` | `SubmitAsync(..., cancellationToken)` | Caller cancellation propagates without auto-retry. `HttpClient.Timeout` raises `MailerClientException` with `IsTimeout == true` (outcome unknown; retry with same `Idempotency-Key`). `202 Accepted` is durable queue acceptance, not inbox delivery. |

---

## 4. Non-Executed Composition Sample (Documentation Only)

> [!NOTE]
> The snippet below is a **non-executed mapping sample** derived from `services/mailer/samples/dotnet/README.md` (`MLR-0090`) and `MailerClientExtensions.Create` / `MailerClient.SubmitAsync`. It is not wired into `Vision.Scan.BFF` and is not executed consumer code.

```csharp
// Composition root (host injects server-scoped credentials from configuration/secret store):
var mailerOptions = new MailerClientOptions
{
    BaseUrl = configuration["Mailer:BaseUrl"] ?? throw new InvalidOperationException("Mailer:BaseUrl is required."),
    ApiKey = configuration["Mailer:ApiKey"] ?? throw new InvalidOperationException("Mailer:ApiKey is required."),
    Timeout = TimeSpan.FromSeconds(10),
};

services.AddSingleton(mailerOptions);
services.AddTransient<MailerClient>(sp =>
    MailerClientExtensions.Create(sp.GetRequiredService<MailerClientOptions>()));

// Adapter call inside admin.notification.deliver handler for event "vision.signup.welcome":
using MailerClient client = serviceProvider.GetRequiredService<MailerClient>();

var intake = new MessageIntakeDto
{
    SenderIdentityId = approvedSenderIdentityId, // Unknown until provisioned
    Recipients = [new MessageRecipientDto { Address = recipientEmail }],
    TemplateId = approvedWelcomeTemplateId,      // Unknown until registered
    TemplateVersion = approvedWelcomeTemplateVersion,
    Variables = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["quickStartUrl"] = VisionSignupWelcomeOutboxEnqueuer.QuickStartUrl,
    },
    CorrelationId = correlationId,
};

// Stable source-event idempotency key: "welcome:{userId:N}"
string idempotencyKey = $"welcome:{userId:N}";

try
{
    MessageAcceptedDto accepted = await client.SubmitAsync(intake, idempotencyKey, cancellationToken);
    // 202 Accepted = durable Mailer queue acceptance (not inbox delivery).
}
catch (MailerClientException ex) when (ex.IsTimeout)
{
    // Outcome unknown: preserve pending outbox and retry with the SAME idempotencyKey.
}
```

---

## 5. Explicit Untested Conditions & Limitations

1. **Documentation/mapping artifact only:** No `Vision.Scan.BFF`, `Coefficiant`, or `Mailer` runtime code was modified or executed for this story.
2. **No `.nupkg` for `Mailer.Clients.DotNet`:** `IsPackable=false` in `Mailer.Clients.DotNet.csproj`; only local Debug assemblies exist, not a qualified NuGet package.
3. **Deployed facts remain `Unknown`:** Deployed runtime, active SendGrid account/domain, template IDs/versions, and callback coverage are unverified.
4. **Gates preserved:** `MLR-0008` (privacy/retention), `MLR-0009` (safety/canary), `MLR-0139`/`MLR-0140` (Vision route/flag/rollback), and `MLR-0248` remain unwaived. Actual consumer wiring requires separate scoped stories.
