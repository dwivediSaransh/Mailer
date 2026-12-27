# Route migration safe failback rehearsal (MLR-0111)

| Field | Value |
|---|---|
| Story | MLR-0111 - Verify safe failback rehearsal |
| Parent | V3 12.10 (2/2), Priority P0, Wave W2, target role A02 |
| Gate | `LOCAL_ENTRY`; local fake/mock only |
| Scope | This file is the only scoped path (`autopilot/projects/mailer/backend/operations/RouteMigrationRunbook.md`) |
| Hard dependency | MLR-0110 (Done), commit `c8e6a4b`, `services/mailer/tests/Mailer.Tests/RouteVersionSwitchTests.cs` |
| Baseline | `feature/mailer-core` |

This document records the safe failback rehearsal for a route-version migration. It is a
verification artifact, not application code. It does not change the Mailer service, the ledger,
views, claims, or receipts; the shared Python workflow owns those.

## 1. Purpose and boundaries

The rehearsal proves that changing only route configuration (audit/version) moves only future
eligible unsent work to the new route version, while accepted and unknown attempts stay on their
old attempt/route, late old-route callbacks remain trusted single facts, a pause or open circuit
cannot be dodged by picking another route, and a failback follows the same constraints.

Boundaries:

- Local fake/mock only: no real SES, DNS write, live Mailer API/worker, real recipient, or
  controlled send.
- No Docker provisioning or container operation for this story.
- The fixture is synchronous and uses a fixed manual clock; it proves selection, admission
  policy, pause/resume audit, and projection behavior, not provider delivery.

## 2. Fixture and actual verification result

Matching fixtures:

- MLR-0110: `RouteVersionSwitchTests.cs` (two route namespaces; new unsent switches, accepted/unknown
  stay old, late old-route callback, replay dedupe).
- MLR-0087: `RoutePauseTests.cs` (circuit open/half-open/single probe, pause/resume audit,
  pause precedence, no alternate route, resume probe behavior).
- Supporting focused suites: `DispatchAdmissionTests.cs` and `RouteSelectionTests.cs` for final
  admission, suppression, and route-selection refusals.

Actual runs from `services/mailer` with the installed global SDK `C:/Program Files/dotnet/dotnet.exe`
(11.0.101), targeting `net10.0`:

```text
"C:/Program Files/dotnet/dotnet.exe" test tests/Mailer.Tests/Mailer.Tests.csproj --nologo `
  --filter "FullyQualifiedName~RouteVersionSwitchTests|FullyQualifiedName~RoutePauseTests" `
  --verbosity minimal
```

Result: exit `0`; `Passed: 26, Failed: 0, Skipped: 0, Total: 26` (5 MLR-0110 + 21 MLR-0087).

Expanded run including final admission and route selection:

```text
"C:/Program Files/dotnet/dotnet.exe" test tests/Mailer.Tests/Mailer.Tests.csproj --nologo `
  --filter "FullyQualifiedName~RouteVersionSwitchTests|FullyQualifiedName~RoutePauseTests|FullyQualifiedName~DispatchAdmissionTests|FullyQualifiedName~RouteSelectionTests" `
  --verbosity minimal
```

Result: exit `0`; `Passed: 57, Failed: 0, Skipped: 0, Total: 57`. The test run rebuilt the test
project and its dependencies; no source file was modified by the run.

Relevant MLR-0110 tests that carry the rehearsal evidence:

- `NewUnsent_Switches_To_The_Single_Eligible_Route_Of_Its_Namespace`
- `NewUnsent_In_Old_Namespace_Does_Not_Jump_To_The_New_Namespace_Route`
- `Accepted_Attempt_Keeps_The_Old_Route_When_A_New_Route_Is_Eligible`
- `Unknown_Attempt_Keeps_The_Old_Route_Even_When_It_Is_Paused_And_A_New_Route_Is_Eligible`
- `Late_Accepted_Callback_From_Old_Route_Is_One_Fact_Attributed_To_The_Old_Attempt`

Relevant MLR-0087 pause/circuit tests include `Pause_Refuses_Route_Even_When_The_Circuit_Is_Closed`,
`Resume_Restores_Use_And_Is_Audited`, `Paused_Route_Is_Not_Replaced_By_A_Second_Route_For_The_Same_Scope`,
`Paused_Route_With_Elapsed_Open_Circuit_Does_Not_Burn_The_Probe_After_Resume`,
`Circuit_HalfOpen_Admits_Exactly_One_Probe`, and `Audit_Is_Append_Only_And_Keeps_Pause_Then_Resume_Order`.

## 3. Rehearsal phases

### 3.1 Pause

Action: pause the route being retired with an operator and a reason at a recorded time.

Observed decisions:

- `RoutePauseService.PauseRoute` appends an audit event containing route version, scope, operator,
  reason, `paused_at`, and later `resumed_at`; the audit never contains a credential reference.
- `RoutePauseService.Evaluate` refuses the pinned route with `Paused` and names the pause, before
  consulting the circuit. The pause is authoritative: a paused route cannot advance an open circuit
  to half-open or burn its only probe (`RoutePauseService.Evaluate` lines 247-262; `RouteHealthService.Peek`
  used for the paused read at line 252).
- A fresh attempt on the paused route is denied with `Paused` and a null route; the selection result
  carries no alternate route. MLR-0110 asserts this for a new unsent attempt in the old namespace.
- Pausing one route does not block another, and pausing does not open or close the circuit; a pause
  with failures still resumes to the same breaker state (MLR-0087 `Pause_Refuses_Route_Even_When_The_Circuit_Is_Closed`,
  `Pause_Of_One_Route_Does_Not_Block_Another_Route`, `Paused_Route_With_Failures_Still_Resumes_To_A_Closed_Circuit`).
- Repeated pause appends a new event, supersedes the active pause, and keeps the full audit;
  resume without an active pause is refused rather than silently accepted
  (`Repeated_Pause_Appends_A_New_Event_And_Supersedes_The_Active_Pause`,
  `Resume_Of_An_Unpaused_Route_Is_Refused`).

### 3.2 Drain

Definition: stop new work on the old route without touching attempts that already have a transport
outcome. Drain is not a bulk requeue and not a silent reroute.

Observed decisions:

- A new unsent attempt in the old namespace selects the old version even when a newer version is
  eligible elsewhere. The audit says the eligible route was pinned and that no fallback was
  considered; the old version is not stolen by the new namespace
  (`NewUnsent_In_Old_Namespace_Does_Not_Jump_To_The_New_Namespace_Route`).
- Terminal attempts keep their old route. An accepted attempt returns its prior route without
  consulting any alternate; an unknown attempt does the same, even when the old route is paused
  (`Accepted_Attempt_Keeps_The_Old_Route_When_A_New_Route_Is_Eligible`,
  `Unknown_Attempt_Keeps_The_Old_Route_Even_When_It_Is_Paused_And_A_New_Route_Is_Eligible`).
  Terminality, not the pause, preserves the old attempt; the pause denial is not applied to a
  terminal selection because there is no next handoff.
- If an attempt is already pinned and a different route is eligible, re-selection is refused
  (`AttemptAlreadyPinned`) with no alternate. A new unsent attempt that is already pinned to the
  same route keeps it only after the pause/circuit gate allows it (`RouteSelectionService.SelectNewUnsent`,
  lines 280-331).
- A denied selection carries no route at all, so a caller cannot accidentally use an allowed-looking
  fallback.

Drain rule: pause/retire the old version, let the registry resolve exactly one eligible version per
scope/identity, and never select a second route as a fallback. If the old and new versions would
both be eligible for the same scope and identity, the resolver returns `Ambiguous` and no route;
the operator must change the eligible set explicitly before traffic moves.

### 3.3 Switch

Action: change only route configuration (audit/version) so the new namespace has exactly one
eligible new version.

Observed decisions:

- A new unsent attempt in the new namespace pins the single eligible new version (`vision-tx-r2`)
  with a `route_pinned` audit quoting scope, transport key/instance, and the absence of any
  fallback (`NewUnsent_Switches_To_The_Single_Eligible_Route_Of_Its_Namespace`).
- The new version is not selected for the old namespace, and the old version is not selected for
  the new namespace, when each namespace has its own eligible version. Selection never picks by
  ambiguity.
- The old route remains eligible only for its own namespace until it is retired/paused; it is not
  used as an implicit fallback for the new namespace.
- A later accepted/unknown attempt does not move to the new version: terminal attempts keep their
  prior route and are never re-selected, swapped, or failed over
  (`RouteSelectionService.SelectTerminal`, lines 211-231).

### 3.4 Reconcile

Action: process old-route callbacks after the switch and replay any retried callback.

Observed decisions:

- A late `AcceptedByTransport` on the old attempt/route is one immutable fact. The projection marks
  the old attempt accepted at its fact time; a projection containing only the new attempt still
  shows the new attempt as `Unknown` and its own route. The late fact does not re-pin or re-route
  anything (`Late_Accepted_Callback_From_Old_Route_Is_One_Fact_Attributed_To_The_Old_Attempt`).
- Replaying the same callback with a new ledger id but the same source identity is a duplicate:
  one fact, one row, no second acceptance, no re-routing. The ledger count and applied count stay
  at 3, and the projected recipient stays on the old attempt.
- Event application is append-only and deduplicated by source identity; unmatched/forged events are
  quarantined by the feedback path. The late old-route acceptance remains trusted for attribution
  and does not erase prior facts.
- Reconciliation does not change routing: a fresh new-unsent selection after the late fact still
  pins the new version.

Reconcile rule: one source event maps to one immutable fact; a late callback updates the old
attempt, never creates a duplicate or reopens a terminal attempt; projections are derived, not
mutated by replay.

### 3.5 Failback

Action: restore the old path only after the new path is confirmed unusable, using an explicit
route-configuration change.

Observed and documented constraints:

- Failback is not a silent fallback. If both the old and new versions are eligible for the same
  scope and identity, selection is refused with `Ambiguous` and no route
  (`Paused_Route_Is_Not_Replaced_By_A_Second_Route_For_The_Same_Scope` asserts the resolver ambiguity
  refusal; `RouteSelectionService` maps resolver denials without choosing an alternate).
  The operator must retire/suspend the new version or otherwise make exactly one version eligible
  for the scope, through the audit/version path.
- New unsent work after failback pins the sole eligible version and is gated by pause/circuit. If
  that route is paused, the attempt is denied with `Paused` and no route; if its circuit is open,
  it is denied with `CircuitOpen`; if a probe is outstanding, `CircuitProbeInFlight`. No alternate
  route is considered in any of these cases.
- Accepted/unknown attempts keep their old attempt/route and are never re-pinned during failback.
  This is the same terminality rule as the switch, so failback cannot duplicate or requeue a
  settled attempt.
- Circuit recovery after a pause/resume is controlled: a pause wins before the circuit and a paused
  read does not advance an elapsed open circuit or burn its probe; after resume, the gate issues
  exactly one half-open probe. A successful probe closes the circuit; a failed probe re-opens it
  and starts a new recovery window
  (`Paused_Route_With_Elapsed_Open_Circuit_Does_Not_Burn_The_Probe_After_Resume`,
  `Circuit_HalfOpen_Admits_Exactly_One_Probe`, `Route_Evaluate_Advances_An_Elapsed_Open_Circuit_To_Its_Probe`).
  Failback traffic therefore starts with one probe, not a flood.
- Suppression is evaluated at final admission after the route/circuit gate, per recipient and scope
  (`DispatchAdmission.EvaluateAsync`, lines 277-289; `SuppressionPolicy.Evaluate`, lines 70-118).
  A suppressed recipient is denied with no route and no alternate, so failback cannot route around
  a block. The focused admission suite passes (`DispatchAdmissionTests`).

Failback rule: explicit eligible-set change, one route per allowed decision, terminal attempts
untouched, single probe after recovery, suppression always enforced.

### 3.6 No dual send and no bypass

- One allowed selection carries exactly one immutable route; one denied selection carries no route
  and at least one reason (`RouteSelectionResult`).
- A pause, disabled route, open/probe circuit, ambiguous resolution, missing credentials/capability,
  scope/identity mismatch, or already-pinned conflict is a refusal. No refusal licenses a different
  transport or a caller-chosen provider.
- Final admission re-checks the lease/fence, terminal state, route pin/enablement, pause/circuit,
  and suppression before one recipient handoff, outside the database transaction
  (`DispatchAdmission` lines 237-301). A pause or suppression after admission cannot recall an
  already admitted handoff, but no second send is created by this path.
- Retry/failover is limited to proven preacceptance transient failures under caps/expiry; a timeout
  or crash after possible handoff becomes `Unknown` and is quarantined, never blind-resent or
  failed over (`ReplayPolicy`/`RetryPolicy`, and the `AttemptRouteLifecycle.Unknown` rule in
  `RouteSelectionService`).

## 4. Constraint matrix

| Constraint | Fixture evidence | Code/decision reference |
|---|---|---|
| Future eligible unsent uses the new version | `NewUnsent_Switches_To_The_Single_Eligible_Route_Of_Its_Namespace` | `RouteSelectionService.SelectNewUnsent` -> `TransportResolver.Resolve` |
| Old namespace never jumps to the new namespace route | `NewUnsent_In_Old_Namespace_Does_Not_Jump_To_The_New_Namespace_Route` | scope-scoped resolution; no fallback considered |
| Accepted attempt stays on the old route | `Accepted_Attempt_Keeps_The_Old_Route_When_A_New_Route_Is_Eligible` | `SelectTerminal` returns prior route |
| Unknown attempt stays on the old route, even paused | `Unknown_Attempt_Keeps_The_Old_Route_Even_When_It_Is_Paused_And_A_New_Route_Is_Eligible` | terminality preserves prior route; pause applies to new attempts |
| No duplicate on callback replay | `Late_Accepted_Callback_From_Old_Route_Is_One_Fact_Attributed_To_The_Old_Attempt` | `EventLedger` source-identity dedupe; replay returns `Duplicate` |
| Old callback trusted and attributed | same test: projection old attempt `AcceptedByTransport`, new attempt alone `Unknown` | `StatusProjector.Project` per attempt |
| Pause refuses the pinned route, no alternate | `Pause_Refuses_Route_Even_When_The_Circuit_Is_Closed`, `Paused_Route_Is_Not_Replaced_By_A_Second_Route_For_The_Same_Scope` | `RoutePauseService.Evaluate`; `RouteSelectionDenial.Paused`/`Ambiguous` |
| Pause/resume audit is append-only and explicit | `Pause_Is_Audited_With_Operator_Reason_Scope_And_Time`, `Resume_Restores_Use_And_Is_Audited`, `Audit_Is_Append_Only_And_Keeps_Pause_Then_Resume_Order` | `RoutePauseService.GetAudit`; `RoutePauseRecord.Audit` |
| Resume does not burn a probe after an elapsed open circuit | `Paused_Route_With_Elapsed_Open_Circuit_Does_Not_Burn_The_Probe_After_Resume` | pause uses `Peek`; resume gate issues one probe |
| Half-open admits exactly one probe | `Circuit_HalfOpen_Admits_Exactly_One_Probe`, `Circuit_Reopens_On_A_Failure_After_The_HalfOpen_Probe` | `RouteHealthService.Evaluate`/`RecordOutcome` |
| Final admission refuses paused/terminal/stale routes and suppression | `DispatchAdmissionTests` (all passing in the 57-test run) | `DispatchAdmission.EvaluateAsync`; `SuppressionPolicy.Evaluate` |
| Ambiguity is never resolved by choosing | `Paused_Route_Is_Not_Replaced_By_A_Second_Route_For_The_Same_Scope` | `TransportResolver.Resolve` -> `Ambiguous`; selection maps it without a route |

## 5. Known gaps and untested conditions

- The pause/resume store is in memory; its audit is lost with the process. The fixture proves
  in-memory audit behavior only. A real rehearsal must persist the audit outside the process
  before relying on it after restart.
- The fixture has no separate end-to-end rollback test that registers the old version as the sole
  eligible version in a running registry. It proves the safety property that prevents a silent
  failback (`Ambiguous` refusal) and the terminal/pause/circuit primitives; the registry/config
  change itself is an operator procedure, not an executed fixture step.
- The retention window for old callbacks is not exercised. The fixture proves late callbacks are
  trusted and deduplicated, not how long they remain trusted.
- No real SES, DNS, live Mailer API/worker, real recipient, controlled send, or provider delivery
  was tested. Local fake/mock results do not prove provider acceptance or inbox delivery.
- Multi-worker concurrency, lease fencing under contention, and clock/time-zone behavior beyond a
  fixed manual clock are outside this focused run; admission fencing is covered by its own tests,
  not by this rehearsal fixture.
- The fixture is synchronous and does not model a transport handoff or a provider timeout/unknown
  quarantine path end to end.

## 6. Evidence record

- Command and results: section 2 (exit `0`; 26/26 and 57/57, zero failed/skipped).
- Scope: this file only; no application source, ledger, view, claim, or receipt changes by the agent.
- Whitespace check: `git diff --check` on the scoped staged file must exit `0` with no whitespace
  errors; any pre-existing worktree warnings outside this file are reported separately and are not
  part of this story.
- Commit: a single scoped local commit with story ID `MLR-0111`, containing only this file; the
  exact HEAD revision is passed to `submit --revision` with the original owner and claim IDs.
- Independent review: mandatory by the native runtime before Done; this document is not
  self-accepted Done.