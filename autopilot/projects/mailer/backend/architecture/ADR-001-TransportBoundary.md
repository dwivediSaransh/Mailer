# ADR-001: Transport boundary and dependency inversion

- **Status:** Accepted (decision recorded)
- **Date:** 2026-12-20
- **Story:** MLR-0025 (parent V3 12.01, wave W1a, role A00)
- **Gate:** LOCAL_ENTRY — local fake/mocked delivery only
- **Related:** MLR-0021 (HTTP OpenAPI and error shapes), MLR-0022 (normalized delivery event), MLR-0023 (provider-neutral submission port), MLR-0024 (feedback, reconciliation and queue ports)
- **Inputs:** `autopilot/projects/mailer/docs/CORE_CONTRACT.md`, `Transport_Contract.md`, `API_CONTRACT.md`, project files under `services/mailer/src`

## Context

Mailer is a proposed .NET 10 modular monolith and worker under `services/mailer`; it is not deployed. Provider-specific behaviour (SES, Postal, SMTP, credentials, resource IDs, status codes, signing) must not leak into business records, routing decisions or the HTTP contract, or transports cannot be swapped and delivery cannot be tested locally with the fake adapter. The core must own neutral types and routing policy; adapters own vendor options and configuration; hosts are composition roots.

## Decision

### 1. Layers and dependency direction

| Layer | Project | Owns | Must not contain |
|---|---|---|---|
| HTTP contracts | `Mailer.Contracts` | HTTP v1 request/response DTOs and the delivery-event envelope (snake_case JSON) | Transport types, provider enums, AWS/Postal/SMTP SDKs, persistence models |
| Domain | `Mailer.Domain` | Business model and invariants (stable ids, message/recipient state, suppression, quotas, route versions as domain concepts) | Vendor SDKs, provider configuration, transport calls |
| Ports | `Mailer.Ports` | Provider-neutral interfaces and records for submission, capabilities, feedback normalization, reconciliation and dispatch | Vendor SDK types, credentials, provider-specific option objects |
| Application | `Mailer.Application` | Use cases, orchestration and the routing policy (route resolution, eligibility, retry/quarantine decisions) | Vendor SDKs, adapter option types |
| Infrastructure | `Mailer.Infrastructure` | Cross-cutting technical infrastructure implementations that consume only Contracts/Ports | Vendor SDKs in core business paths |
| Persistence adapter | `Mailer.Persistence.PostgreSql` | PostgreSQL schema/migrations and the persistence port implementation; DB driver and SQL specifics | Vendor-neutral business schema owned by Domain/Application |
| Transport adapters | `Mailer.Transport.Fake`, `Mailer.Transport.Ses` | Vendor/adapter options, credentials resolution, SDK calls, error mapping to neutral `SubmissionOutcome` | References into Application/Domain (adapters depend on Contracts/Ports only) |
| Hosts | `Mailer.Api`, `Mailer.Worker` | Composition roots: wiring, configuration, transport key registry, process lifecycle | Business logic beyond wiring; provider SDK types outside the composition root |

Dependency direction: Contracts and Domain have no project references; Ports references Contracts; Application references Contracts, Domain and Ports; Infrastructure and both adapters reference Contracts and Ports only; hosts reference Application, Contracts and Ports. No core project references an adapter or a host. No project cycles.

### 2. Neutral types and routing policy live in core

`Mailer.Ports` is the only vocabulary crossing the transport boundary. Implemented and covered by `PortContractTests` (MLR-0022/0023/0024):

- `SubmissionOutcome` / `SubmissionResult`: exactly `AcceptedByTransport`, `NotAcceptedTransient`, `NotAcceptedPermanent`, `PolicyBlocked`, `Unknown`; opaque receipt only on acceptance; `ProviderDiagnostic` is redacted free text, not a vendor type.
- `TransportSubmission` / `TransportRecipient`: one pre-admitted recipient, opaque ids, rendered content ref/hash, bounded metadata; credentials, return path and provider configuration are resolved by the adapter from the composition root.
- `TransportCapabilities` / `TransportCapability`: explicit supported/unsupported features; unknown is explicit, never assumed.
- `TransportFeedbackEnvelope` / `TransportNormalizationResult`: trusted ingress-only envelope, normalized facts, quarantine reasons.
- `ReconciliationQuery` / `ReconciliationResult`: only `ProvenNotAccepted` can unlock an ambiguous attempt under explicit policy.
- `DispatchEnqueue*`, `DispatchClaim*`, `DispatchCompletion*`: at-least-once queue semantics with fenced leases.

Routing policy is core-owned: immutable `RouteVersionId` per tenant/stream/sender identity; a `TransportKey`/`InstanceId` selects the adapter; adapter-specific `optionsRef` and `secretRef` stay in adapter/composition configuration. The registry resolves exactly one adapter per attempt; secrets never appear in route payloads or logs. Route switches require second-route verification/authorization and may only affect future unsent attempts; pause/drain rules, retry only proven preacceptance transient failures under caps/expiry, and quarantine of ambiguous handoffs as `Unknown` are core policy, not adapter behaviour. The concrete route-binding record is specified by `Transport_Contract.md` ("Route binding"); it must be added as a neutral Ports/Domain type and must not carry vendor enums.

### 3. Adapters own vendor options; DB business schema stays vendor neutral

- AWS/SES/Postal/SMTP packages and provider types appear only in adapter projects and, at the composition root, in host wiring. Hosts may reference an adapter to compose it; Application/Domain/Ports/Contracts/Infrastructure must not.
- The SES adapter maps provider results and diagnostics into `SubmissionOutcome` and opaque ids; it never exposes an SDK object across `Mailer.Ports` and disables automatic retries for submissions that may already have been handed off.
- The database business schema is neutral: entities, invariants and route/message concepts live in Domain/Application/Ports; PostgreSQL driver, SQL dialect and migrations live only in `Mailer.Persistence.PostgreSql`. Provider-specific persistence is not part of the business schema.
- `Mailer.Contracts` is the only shared DTO surface exposed to hosts/clients; it references no other Mailer project and no external SDK.

### 4. Consequences

Benefits: transport swap and local testing with `Mailer.Transport.Fake`/mocked SES without touching core; clear review boundary for provider leaks; a single neutral outcome vocabulary for retries and reconciliation; the project graph makes accidental core→adapter references visible.

Costs: adapter mapping code (vendor error/status → neutral outcome, vendor options → request) must be maintained; the Ports surface is a stable contract and changes need coordination; route configuration must keep secrets out of payloads and logs.

Risks and mitigations: vendor types leaking via options or records — reviewed in the graph and by targeted grep/build gates; ambiguous retries — adapter retry disabled and `Unknown` quarantined; route mis-selection — immutable version, registry resolved once per attempt, core policy; schema coupling — persistence adapter owns SQL/migrations only.

## Project graph (actual, verified 2026-12-20)

| Project | Project references |
|---|---|
| `Mailer.Contracts` | none |
| `Mailer.Domain` | none |
| `Mailer.Ports` | `Mailer.Contracts` |
| `Mailer.Application` | `Mailer.Contracts`, `Mailer.Domain`, `Mailer.Ports` |
| `Mailer.Infrastructure` | `Mailer.Contracts`, `Mailer.Ports` |
| `Mailer.Persistence.PostgreSql` | `Mailer.Contracts`, `Mailer.Ports` |
| `Mailer.Transport.Fake` | `Mailer.Contracts`, `Mailer.Ports` |
| `Mailer.Transport.Ses` | `Mailer.Contracts`, `Mailer.Ports` |
| `Mailer.Api` | `Mailer.Application`, `Mailer.Contracts`, `Mailer.Ports` |
| `Mailer.Worker` | `Mailer.Application`, `Mailer.Contracts`, `Mailer.Ports` |
| `Mailer.Tests` (test harness) | every library plus both hosts |

No project references an adapter from a core project, no core project references a host, and no cycles exist. `Mailer.Transport.Ses` does not yet reference any AWS SDK package; when implemented it must be the only library project to do so, with host wiring as the composition root.

## Verification (actual, 2026-12-20)

- `dotnet build Mailer.sln` → Build succeeded, 0 warnings, 0 errors (net10.0, global SDK 11.0.101).
- `dotnet test tests/Mailer.Tests/Mailer.Tests.csproj --filter "FullyQualifiedName~PortContractTests" --no-build` → 17/17 passed, 0 failed.
- Provider-term scan of core sources/projects (`Amazon|AWSSDK|SES|Postal|SendGrid|Mailgun|provider`, excluding comments and the neutral `ProviderDiagnostic` field names) → 0 hits in `Mailer.Contracts`, `Mailer.Domain`, `Mailer.Application`, `Mailer.Ports`, `Mailer.Infrastructure`, `Mailer.Persistence.PostgreSql`.
- `git diff --check` on the scoped change → no whitespace errors.
- Scope: one new file, `autopilot/projects/mailer/backend/architecture/ADR-001-TransportBoundary.md`; no code, ledger or other files changed.

## Known gaps and out-of-scope conditions

- The SES adapter is not implemented or wired yet (no AWS SDK reference exists); the "only adapter/composition references AWS" rule is currently vacuously satisfied and must be re-checked when `Mailer.Transport.Ses` gains its SDK.
- Hosts are health/startup skeletons; runtime composition of adapters, persistence and queues is not exercised, so this ADR verifies the boundary and graph, not a running delivery path.
- `Mailer.Domain`, `Mailer.Application`, `Mailer.Infrastructure` and `Mailer.Persistence.PostgreSql` are project shells; their implementations must follow this boundary in later stories.
- Real SES, DNS, live credentials, production quotas and real delivery are outside LOCAL_ENTRY; local fake/mocked evidence does not prove provider behaviour.
