# Transport Cost Model & TCO Report Shape (MLR-0179)

| Field | Value |
|---|---|
| Story | MLR-0179 - Draft a transport cost comparison from reviewed usage facts |
| Parent | V3 12.12 (unit 2/2), Priority P1, Wave W4a, target role A06 |
| Gate | `MAILER_LOCAL_OPTIONAL_20261231` ([local-optional-coding-20261231.json](../../governance/decisions/local-optional-coding-20261231.json)) |
| Scope | `autopilot/projects/mailer/backend/operations/TransportCostModel.md` (only) |
| Hard dependency | `MLR-0178` (Done, commit `e679c0f449c48a1c29fc44ac950b858818328511`) |
| Measured acceptance | Retained by `MLR-0234` ([mlr-0234.md](../../agent-packages/gated/mlr-0234.md) -> `autopilot/projects/mailer/backend/evidence/G6Decision.md`, held under `G4_SIGNOFF; SELFHOST_LAB; G6_DECISION`) |
| Baseline | `feature/mailer-core` |

This document defines the transport Total Cost of Ownership (TCO) report shape, input separation, and parametric scenario/sensitivity model derived from the reviewed `MLR-0178` usage-fact contracts. It is a local design and operations modeling artifact, not application code and not measured economic proof.

---

## 1. Boundaries and Non-Claims

1. **No measured self-host economics:** No production, staging, or live provider delivery data, invoices, or operational time logs exist in this local lane.
2. **No realized break-even:** Any break-even volume or cost crossover shown below is an algebraic sensitivity formula over explicit assumptions, not a realized or observed break-even.
3. **No synthetic zeros for missing data:** Consistent with `MLR-0178`, unknown billing units, unknown infrastructure/operational effort, and zero-acceptance complaint rates remain `null` / `Unknown` and are never coerced to `0`.
4. **Measured acceptance deferred to `MLR-0234`:** Actual sample counts/coverage, measured provider cost, operational incidents, reputation, queue age, and the sponsor `coexist/expand/rollback` decision remain gated in `MLR-0234` (`G6Decision.md`).

---

## 2. TCO Report Shape (Derived from MLR-0178)

The report shape consumes the exact types implemented in `MLR-0178`:
- Domain fact: `TransportUsageFact` (`services/mailer/src/Mailer.Domain/Usage/TransportUsageFact.cs`), `BillingUnitBasis`, `TransportEffort`
- Application rollup: `TransportHealthRollup`, `RouteCostInput`, `RouteHealthSummary`, `TransportHealthRollupResult`, `AggregatedTransportFactSummary` (`services/mailer/src/Mailer.Application/Usage/TransportHealthRollup.cs`)

Each report row is keyed by `(Scope, RouteVersionId)` (or `(TenantId, RouteVersionId, UtcDate)` for daily `RouteHealthSummary` rows) and separates five distinct sections:

### 2.1 Submission & Remote Outcome Counts

| Field | Source Symbol | Meaning |
|---|---|---|
| `AcceptedCount` | `TransportUsageFact.AcceptedCount` / `RouteHealthSummary.AcceptedCount` | Local transport acceptance count (denominator for `ComplaintRate`) |
| `NotAcceptedTransientCount` | `TransportUsageFact.NotAcceptedTransientCount` | Transient local rejection count |
| `NotAcceptedPermanentCount` | `TransportUsageFact.NotAcceptedPermanentCount` | Permanent local rejection count |
| `PolicyBlockedCount` | `TransportUsageFact.PolicyBlockedCount` | Policy-blocked count |
| `UnknownOutcomeCount` | `TransportUsageFact.UnknownOutcomeCount` | Unresolved local submission outcome count |
| `NoSubmissionOutcomeCount` | `RouteHealthSummary.NoSubmissionOutcomeCount` | Daily rollup recipients lacking a submission outcome |
| `RemoteAcceptedCount` | `TransportUsageFact.RemoteAcceptedCount` | Remote provider/MTA accepted count |
| `DelayCount` | `TransportUsageFact.DelayCount` | Remote deferral/delay count |
| `BounceCount` | `TransportUsageFact.BounceCount` | Remote bounce count |
| `ComplaintCount` | `TransportUsageFact.ComplaintCount` | Remote complaint count |
| `ComplaintRate` | `TransportUsageFact.ComplaintRate` | `ComplaintCount / AcceptedCount` when `AcceptedCount > 0`, else `null` |

### 2.2 Billed Units & Effort Attributes

| Field | Source Symbol | Null / Unknown Semantics |
|---|---|---|
| `BillingBasis` | `BillingUnitBasis` (`Unknown`, `Synthetic`, `AcceptedRecipients`, `DispatchAttempts`) | `Unknown` when basis is unmeasured or mixed across aggregated facts |
| `BilledUnits` | `TransportUsageFact.BilledUnits` / `AggregatedTransportFactSummary.BilledUnits` | `null` whenever `BillingBasis == Unknown` or constituent facts mix bases |
| `InfraEffortUnits` | `TransportEffort.InfraEffortUnits` | `null` if any constituent fact has unknown infra effort |
| `OpsEffortUnits` | `TransportEffort.OpsEffortUnits` | `null` if any constituent fact has unknown ops effort |

### 2.3 Coverage & Completeness Flags

| Flag / Field | Source Symbol | Purpose in TCO Report |
|---|---|---|
| `HealthCoverage` / `OverallCoverage` | `KpiCoverage` | Distinguishes `Complete` vs. `Unknown` / `Missing` |
| `OutcomesReconcile` | `RouteHealthSummary.OutcomesReconcile` | Verifies submission outcome partition matches `UniqueRecipientOutcomes` |
| `HasUnknownBilling` | `TransportUsageFact.HasUnknownBilling` / `RouteHealthSummary.HasUnknownBilling` | Gates monetary billing calculation (`null` if `true`) |
| `HasUnknownEffort` | `TransportUsageFact.HasUnknownEffort` / `RouteHealthSummary.HasUnknownEffort` | Gates infra/ops cost calculation (`null` if `true`) |
| `HasUnknownCoverage` | `RouteHealthSummary.HasUnknownCoverage` / `TransportHealthRollupResult.HasUnknownCoverage` | Flags any partial, quarantined, or unmeasured row |

---

## 3. Separation of Measured Facts, Assumptions, and Missing Inputs

To prevent unverified estimates from being presented as observed economics, every TCO report instance must partition its inputs into three buckets:

### 3.1 Measured Facts (Observed in Local Scope)

- **Code & contract verification (`MLR-0178`):** `TransportUsageFact`, `TransportEffort`, `RouteCostInput`, `RouteHealthSummary`, `AggregatedTransportFactSummary`, and `TransportHealthRollup` are implemented and verified against synthetic/in-memory fixtures in `services/mailer/tests/Mailer.Tests/TransportHealthTests.cs` (6 tests passing).
- **Live/staging delivery facts:** **None.** Zero production or staging `DeliveryEvent` or `TransportUsageFact` records have been collected in this lane.

### 3.2 Explicit Assumptions (Unmeasured Parameters)

Any comparison run before `MLR-0234` must label these as **assumptions**, not facts:
1. **Unit tariff ($p_r$):** Assumed price per `BilledUnits` for a given `BillingUnitBasis` (`AcceptedRecipients` vs. `DispatchAttempts`) and fixed monthly plan fee ($\text{FixedFee}_r$).
2. **Effort-to-currency rates ($r_{\text{infra}}, r_{\text{ops}}$):** Assumed monetary cost per `InfraEffortUnits` and `OpsEffortUnits`.
3. **Basis homogeneity:** Within a compared route group, `BillingUnitBasis` is uniform (otherwise `AggregatedTransportFactSummary.BilledUnits` is `null`).
4. **Incident & support multipliers:** Assumed on-call hours per bounce/complaint spike or blocklist event, and assumed support-ticket rate per 1,000 messages.

### 3.3 Missing Inputs (Required for Measured Acceptance in MLR-0234)

| Category | Missing Inputs | Impact on Current Report |
|---|---|---|
| **Provider Bill** | Actual incumbent (SendGrid) and managed relay (AWS SES) invoices, volume tier discounts, dedicated IP fees, and provider billing reconciliation (`MLR-0156`). | `BillingBasis` is `Unknown` or `Synthetic`; $C_{\text{bill}, r}$ cannot be certified. |
| **Labor** | Measured engineering, SRE, and on-call hours for IP warm-up, bounce/complaint triage, TLS/DKIM/DMARC rotation, and MTA patching; loaded hourly rate. | `OpsEffortUnits` is `null` in unmeasured runs; $C_{\text{ops}, r}$ is unverified. |
| **Infrastructure** | Measured compute, queue/storage, egress bandwidth, static/Elastic IPs, DNS/monitoring tooling, and NAT/relay host spend. | `InfraEffortUnits` is `null` in unmeasured runs; $C_{\text{infra}, r}$ is unverified. |
| **Abuse & Reputation** | Real-world `ComplaintRate`, blocklist/delisting incidents, feedback-loop processing load, and deliverability remediation cost. | Not yet measured; `ComplaintRate` is only defined on synthetic fixtures. |
| **Support** | Measured customer support ticket volume, escalation time, and paid provider support tier fees. | Not modeled in `TransportUsageFact`; must be joined externally in `MLR-0234`. |

---

## 4. Scenario Formula and Sensitivity Model

### 4.1 Total Cost Formula

For route $r$ over evaluation window $T$, total modeled cost $\text{TCO}_r(T)$ is defined **only when all five component inputs are non-null**:

$$\text{TCO}_r(T) = C_{\text{bill}, r}(T) + C_{\text{infra}, r}(T) + C_{\text{ops}, r}(T) + C_{\text{abuse}, r}(T) + C_{\text{support}, r}(T)$$

where:
- **Provider billing:** $C_{\text{bill}, r}(T) = \text{FixedFee}_r(T) + p_r \cdot \text{BilledUnits}_r(T)$ (if `HasUnknownBilling` is `true`, $C_{\text{bill}, r} = \text{null}$)
- **Infrastructure:** $C_{\text{infra}, r}(T) = \text{BaseInfra}_r(T) + r_{\text{infra}, r} \cdot \text{InfraEffortUnits}_r(T)$ (if `!Effort.IsInfraKnown`, $C_{\text{infra}, r} = \text{null}$)
- **Operations labor:** $C_{\text{ops}, r}(T) = r_{\text{ops}, r} \cdot \left(\text{OpsEffortUnits}_r(T) + H_{\text{incident}, r}(T)\right)$ (if `!Effort.IsOpsKnown`, $C_{\text{ops}, r} = \text{null}$)
- **Abuse & reputation:** $C_{\text{abuse}, r}(T) = c_{\text{remed}, r} \cdot N_{\text{incident}, r}(T) + \text{Penalty}_{\text{reputation}, r}(T)$ (external input; `null` until measured)
- **Support:** $C_{\text{support}, r}(T) = \text{SupportTierFee}_r(T) + r_{\text{support}} \cdot H_{\text{support}, r}(T)$ (external input; `null` until measured)

Effective cost per remotely accepted message (defined only when `RemoteAcceptedCount > 0` and $\text{TCO}_r(T)$ is non-null):

$$\text{UnitCost}_{\text{remote}, r}(T) = \frac{\text{TCO}_r(T)}{\text{RemoteAcceptedCount}_r(T)}$$

Using `RemoteAcceptedCount` instead of `AcceptedCount` ensures routes with high bounce or drop rates reflect a higher effective cost per delivered message.

### 4.2 Parametric Break-Even Expression (Algebraic Only)

When comparing a **variable-dominant route** $A$ (e.g., managed API/incumbent) against a **fixed-plus-ops route** $B$ (e.g., self-hosted MTA) over volume $V = \text{BilledUnits}(T)$ (assuming common `BillingUnitBasis` and equal remote acceptance ratio $\alpha_A = \alpha_B$):

$$V^* = \frac{\left(F_B + C_{\text{infra}, B} + C_{\text{ops}, B} + C_{\text{abuse}, B} + C_{\text{support}, B}\right) - \left(F_A + C_{\text{infra}, A} + C_{\text{ops}, A} + C_{\text{abuse}, A} + C_{\text{support}, A}\right)}{p_A - p_B}$$

for $p_A > p_B$. If the numerator is $\le 0$ or $p_A \le p_B$, no volume break-even exists under those parameters.

### 4.3 Sensitivity Drivers

| Sensitivity Lever | Direction of Effect on Self-Host ($B$) vs. Managed ($A$) | Why It Matters |
|---|---|---|
| **Volume ($V$)** | Higher $V$ favors lower variable rate $p_B$ only if fixed/ops overhead stays bounded. | Low-volume streams rarely amortize fixed infra + on-call labor. |
| **Ops & incident hours ($C_{\text{ops}, B}$)** | Each additional on-call/remediation hour shifts $V^*$ upward by $\frac{r_{\text{ops}}}{p_A - p_B}$ units. | Small labor underestimates dominate low-to-medium volume TCO. |
| **Abuse / blocklist events ($C_{\text{abuse}, B}$)** | Reputation incidents add both direct remediation hours and lower `RemoteAcceptedCount`, raising $\text{UnitCost}_{\text{remote}, B}$. | Comparing raw `AcceptedCount` without remote outcomes hides deliverability loss. |
| **Billing basis mismatch** | `DispatchAttempts` (includes retries) vs. `AcceptedRecipients` changes `BilledUnits` for the same `RemoteAcceptedCount`. | Must normalize to `UnitCost_remote` before comparing routes. |
| **Support overhead ($C_{\text{support}}$)** | Unmeasured ticket load can erase nominal per-message savings. | Must be tracked per route in `MLR-0234`. |

---

## 5. Verification and Evidence References

- **Hard dependency receipt (`MLR-0178`):** `Done`, commit `e679c0f449c48a1c29fc44ac950b858818328511` on `feature/mailer-core`.
- **Governance decision:** `autopilot/projects/mailer/governance/decisions/local-optional-coding-20261231.json` (`MAILER_LOCAL_OPTIONAL_20261231`).
- **Downstream measured acceptance:** `MLR-0234` (`autopilot/projects/mailer/agent-packages/gated/mlr-0234.md` -> `autopilot/projects/mailer/backend/evidence/G6Decision.md`).
- **Local verification command outputs:**
  - `dotnet --list-sdks` -> `11.0.101 [C:\Program Files\dotnet\sdk]` (exit `0`).
  - `dotnet test tests/Mailer.Tests/Mailer.Tests.csproj --filter "FullyQualifiedName~TransportHealthTests" --nologo --verbosity minimal` -> `Passed! - Failed: 0, Passed: 6, Skipped: 0, Total: 6, Duration: 259 ms - Mailer.Tests.dll (net11.0)` (exit `0`; synthetic/in-memory fixtures only).
  - Untested / unmeasured conditions: no live email, no AWS/SES or SendGrid API calls, no DNS writes, no production/staging billing invoices, and no measured labor, infrastructure, abuse, or support logs (`MLR-0234` retains measured acceptance).
