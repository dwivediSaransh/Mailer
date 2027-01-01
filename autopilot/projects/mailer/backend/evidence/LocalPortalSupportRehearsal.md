# MLR-0324 - Local Portal and Support Rehearsal Evidence

- **Story**: `MLR-0324` (local companion to `MLR-0209`)
- **Gate / Baseline**: `MAILER_LOCAL_EXTERNAL_BASELINE` (`autopilot/projects/mailer/governance/decisions/remaining-backlog-evidence-baseline.json`, `canonicalCommitAtCapture: aea47e7d4cf61d1c19a15423ba895d247711638d`)
- **Deployment / Support Boundary**: Local rehearsal only. The portal remains default-off (`Mailer:Endpoints:PortalEnabled` defaults to `false`). No feature is deployed, and no support SLA or commitment is made.

## 1. Verified Predecessor Receipts

| Story | Status | Commit / Revision | Scope Summary |
| --- | --- | --- | --- |
| `MLR-0205` | Done | `f072cc9984b5d8e3c63bd521001bd788be8ccd86` | Portal backend read-model endpoints (`PortalEndpoints.cs`, `PortalEndpointTests.cs`, `Program.cs`) |
| `MLR-0206` | Done | `ef638a7f8d32e056255afe7fbc8563f18a17d002` | Distinct Angular portal shell (`apps/mailer`) |
| `MLR-0207` | Done | `beb213e602a4fe4912738f20074ea645225c9afd` | Isolated domain status and usage Angular views |
| `MLR-0208` | Done | `3f179f0f8980a47cd8297aa91d5071140884de55` | Isolated suppression and support Angular views |
| `MLR-0209` | To Do (Held) | `—` | Held by `G4_SIGNOFF` and `EXTERNAL_BETA_SCOPE` |

## 2. End-to-End Code Trace

### Host Composition & Session Isolation (`services/mailer/src/Mailer.Api/Program.cs`, `PortalEndpoints.cs`)
- `Program.cs` maps `app.MapPortalEndpoints()` only when `Mailer:Endpoints:PortalEnabled` is `true` (default-off).
- `PortalEndpoints.SelectDefaultAuthentication` forwards `/v1/portal/*` requests to `SkipApiKeyScheme` so `X-Api-Key` send credentials cannot authenticate portal routes.
- `Authorize(Access)` sets `Cache-Control: no-store`, authenticates `MailerPortalSession`, resolves `IPortalGrantResolver` (failing closed with `503` if unconfigured or on DB/crypto errors), and enforces mutually exclusive grants:
  - `Access.Member`: `!grant.IsSupportOperator && grant.MemberRole is CustomerProjectRole role && Enum.IsDefined(role)`
  - `Access.ProjectLog`: `Access.Member` plus `grant.CanReadProjectLog == true`
  - `Access.Support`: `grant.IsSupportOperator && grant.MemberRole is null`

### Views & Endpoints
1. **Domains** (`apps/mailer/src/app/domain-status.component.ts` -> `PortalApiService.readDomain` -> `GET /v1/portal/domains/{id:guid}`)
   - Angular validates UUID format locally and maps HTTP `404` to `empty`, `401`/`403` to `denied`, and other errors to `unavailable`.
   - Backend requires `Access.Member`, queries `IPortalDomainStatusReader.ReadAsync(scope, id)` using server-resolved `grant.Scope`, verifies `domain.Id == id && domain.Scope == scope` (else `404`), and returns only `Id`, `Domain`, lowercase `status`, `LastCheckedAt`, `VerifiedAt`, `driftDetected: null`, `routeDisabled: null` (excluding verification tokens and DNS record values).
2. **Delivery Log** (`apps/mailer/src/app/delivery-log.component.ts` -> `PortalApiService.readDeliveryLog` -> `GET /v1/portal/events`)
   - Angular validates optional `messageId` UUID (rejecting all-zero GUID), sends `limit=25`, and resets `cursor` when `messageId` changes.
   - Backend requires `Access.ProjectLog`, unprotects `cursor` via `IDataProtectionProvider` purpose `"Mailer.Portal.EventCursor.v1"` bound to `(Tenant, App, messageId ?? "all")`, queries keyed `EventQueryEndpoints.IEventQueryReader`, protects each `EventId` via `"Mailer.Portal.EventId.v1"` bound to `(Tenant, App)`, and projects `{ eventId, messageId, type, occurredAt, observedAt }`.
3. **Usage** (`apps/mailer/src/app/usage.component.ts` -> `PortalApiService.readUsage` -> `GET /v1/portal/usage`)
   - Angular requests the last 7 complete UTC days with `limit=7`, distinguishing `empty` (`items.length === 0`) from `denied` (`401`/`403`) and `unavailable` (`404`/`503` with Retry).
   - Backend requires `Access.Member`, enforces UTC offset `0` on `from`/`to`, validates `UsageQuery.Create` and `continuation.BucketKey == scope.Stream.Value`, calls keyed `IUsageQueryReader`, verifies `page.Scope == scope` and all items match `(Tenant, App, Stream)` (else `503`), and returns `{ fromInclusive, toExclusive, totals, totalsReconcile, items, nextCursor, hasMore }`.
4. **Suppressions** (`apps/mailer/src/app/suppressions.component.ts` -> `PortalApiService.readSuppressions` -> `GET /v1/portal/suppressions` & `GET /v1/portal/suppressions/{id:guid}`)
   - Angular filters by `"" | "complaint" | "invalid_recipient"`, resets cursor on filter change, and displays `maskedRecipient`, `reason`, and `createdAt`.
   - Backend requires `Access.Member`, protects cursor via `"Mailer.Portal.SuppressionCursor.v1"` bound to `(Tenant, App, Stream, selectedReason ?? "all")`, excludes `SuppressionScopeKind.Global` and out-of-scope records (`IsVisibleSuppression`), and masks recipients with `SuppressionQuery.MaskRecipient`. Detail lookup returns `404` for absent, foreign, or global records.
5. **Assigned Support-Case Lookup** (`apps/mailer/src/app/support.component.ts` -> `PortalApiService.readSupportCase` -> `GET /v1/portal/support/cases/{id:guid}`)
   - Angular validates UUID locally and maps `404` to `empty`.
   - Backend requires `Access.Support`, calls `IPortalSupportReader.ReadAndAuditAsync(id, grant.ActorId, grant.Scope.Tenant, grant.Scope.App)` (which verifies assignment and durably records audit access before returning), returns `404` for absent/foreign/unassigned cases, `503` if audit fails, and projects only `{ id, state, diagnosis }`.

## 3. Role and Tenant Isolation Rules Passing in `PortalEndpointTests`

The 6 in-memory `Mailer.Tests.PortalEndpointTests` facts passed and verified:
- `RealHostKeepsThePortalOffByDefault`: Default host returns `404` for `/v1/portal/*` while `/health` returns `200`.
- `MissingPortalCompositionAndSendKeyAloneCannotRead`: Missing portal composition returns `503`; `X-Api-Key` send key without `MailerPortalSession` returns `401`; authenticated session without a grant returns `403`.
- `DomainAndSuppressionUseOnlyTheServerScopeAndMaskPrivateFields`: Enforces server `Scope`, masks private fields, returns identical `404` for absent and foreign domain IDs, hides `Global` suppressions (`404`), rejects `POST` (`405`), and rejects query-string `tenantId` overrides (`400`).
- `ProjectLogRequiresASeparateProjectGrantAndReducesTheResult`: Enforces `CanReadProjectLog == true` (`403` otherwise), strips internal/provider fields, protects `eventId` and `nextCursor`, and rejects malformed, unprotected, `eventId`-as-cursor, cross-`messageId`, and cross-project cursors (`400`).
- `UsageReturnsAnAuthorizedEmptyWindowAndRejectsInvalidOrForeignInput`: Returns authorized empty window (`200`), rejects invalid `limit`, duplicate query keys, inverted dates, foreign-stream cursors, and `appId` query overrides (`400`), and fails closed (`503`) on scope mismatch.
- `SupportIsCaseScopedAndReturnsNothingWhenAuditIsUnavailable`: Denies customer `Admin` role (`403`, 0 audits), denies support operator on `/usage` (`403`), returns `404` for missing or foreign-tenant cases without auditing, fails closed (`503`) when audit fails, and returns `{ id, state, diagnosis }` with 1 audit record when assigned.

## 4. Executed Commands, Test Counts, and Environment Blockers

| Check | Command | Result / Counts | Exit Status |
| --- | --- | --- | --- |
| .NET SDK | `dotnet --list-sdks` | `11.0.101 [C:\Program Files\dotnet\sdk]` | `0` |
| Backend (`PortalEndpointTests` in-memory) | `dotnet test C:/Projects/Mailer/services/mailer/tests/Mailer.Tests/Mailer.Tests.csproj --no-build --filter "FullyQualifiedName~Mailer.Tests.PortalEndpointTests." --verbosity minimal` | `Passed: 6, Failed: 0, Skipped: 0, Total: 6` | `0` |
| Backend (`PortalEndpointTests` filter incl. Postgres) | `dotnet test C:/Projects/Mailer/services/mailer/tests/Mailer.Tests/Mailer.Tests.csproj --filter PortalEndpointTests --verbosity normal` | `Total: 10, Passed: 6, Failed: 4` (`PostgresPortalEndpointTests.*` failed: `mailer-test-postgres-shared` / `MAILER_POSTGRES_TEST_CONNECTION` unavailable) | `1` |
| Frontend Vitest (`apps/mailer`) | `npm test` (`ng test --watch=false`) | Blocked by Node.js `v24.14.0` (`@angular/cli` requires `^22.22.3 \|\| ^24.15.0 \|\| >=26.0.0`); 0 Vitest specs executed | `0` (CLI version gate exited without running tests) |
| Frontend Build (`apps/mailer`) | `npm run build` (`ng build`) | Blocked by same Node.js `v24.14.0` version gate; 0 build artifacts produced | `0` (CLI version gate exited without building) |

## 5. Open Acceptance Items (Abuse Queue, SLA, and Portal Release)

1. **Admin abuse queue**: Case creation, triage, assignment, and abuse-response workflows are outside this read-only portal slice and remain unimplemented/unrehearsed here.
2. **Support SLA policy**: No support response-time SLA, escalation policy, or support commitment is established by this local fixture rehearsal.
3. **Approved portal release (`MLR-0209`)**: Remains gated by `G4_SIGNOFF` and `EXTERNAL_BETA_SCOPE`, requiring live `MailerPortalSession` IdP composition, durable PostgreSQL grant/audit/read-model host wiring, and explicit `PortalEnabled` activation approval.
4. **Environment tooling gaps in this rehearsal**: Re-running `apps/mailer` (`ng test` / `ng build`) requires Node.js `>=24.15.0` (or `>=22.22.3` / `>=26.0.0`), and re-running the 4 `PostgresPortalEndpointTests` requires `MAILER_POSTGRES_TEST_CONNECTION` or the pre-provisioned `mailer-test-postgres-shared` container.
