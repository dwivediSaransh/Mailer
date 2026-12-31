# Offline Self-Host Cost and Dedicated-IP Decision Model (MLR-0312)

| Field | Value |
|---|---|
| Story | `MLR-0312` - Prepare an offline self-host cost and dedicated-IP decision model |
| Gate | `MAILER_LOCAL_PARALLEL_BACKLOG` ([local-parallel-backlog.json](../../governance/decisions/local-parallel-backlog.json)) |
| Scope | `autopilot/projects/mailer/backend/architecture/SelfHostCostScenarioDraft.md` (only) |
| Hard dependency | `MLR-0178` (`Done`, commit `e679c0f449c48a1c29fc44ac950b858818328511`) |
| Companion for | `MLR-0219` ([mlr-0219.md](../../agent-packages/gated/mlr-0219.md), held under `G4_SIGNOFF; SELFHOST_LAB`) |
| Related gated stories | `MLR-0220` ([mlr-0220.md](../../agent-packages/gated/mlr-0220.md)), `MLR-0221` ([mlr-0221.md](../../agent-packages/gated/mlr-0221.md)) |
| Baseline | `feature/mailer-core` |

This document defines an **offline, symbolic** self-host cost, sensitivity, and dedicated-IP warm-up decision model for `MLR-0312`. It is a local preparation artifact for `MLR-0219` and does **not** authorize any purchase, IP reservation, rollout, DNS change, or transport selection.

---

## 1. Boundaries and Non-Claims

1. **No purchase, rollout, or selection:** This draft does not select between managed relays (e.g., AWS SES / incumbent) and a self-hosted MTA, does not authorize IP/infrastructure spend, and does not enable any runtime transport wiring.
2. **No measured provider or host economics:** No production or staging invoices, static-IP quotes, host telemetry, queue-age distributions, backup drill timings, or on-call labor logs exist in this local lane.
3. **No synthetic zeros for missing evidence:** Consistent with `MLR-0178` (`TransportUsageFact` and `TransportHealthRollup`), unknown billing units, unknown infrastructure/operational effort, and zero-acceptance complaint rates (`AcceptedCount == 0`) remain `null` / `Unknown` and are never coerced to `0`.
4. **Assumptions vs. observations separated:** All cost scenarios and sensitivity levers below are **symbolic algebraic expressions** over explicit assumptions. Only the code contracts, architectural invariants, and local verification results cited in Section 2 and Section 8 are **observed** in this repository.

---

## 2. Traceability to Repository Inputs and Documented References

| Artifact / Concept in This Draft | Repository Input / Reference | Observed Role in Codebase / Docs |
|---|---|---|
| Route usage, acceptance, remote outcomes, `ComplaintRate`, `BillingUnitBasis`, `TransportEffort` | `services/mailer/src/Mailer.Domain/Usage/TransportUsageFact.cs` (`MLR-0178`) | Immutable domain fact keeping `AcceptedCount` separate from `RemoteAcceptedCount`, `DelayCount`, `BounceCount`, `ComplaintCount`; `ComplaintRate` is `null` when `AcceptedCount == 0`; `HasUnknownBilling` / `HasUnknownEffort` flag unmeasured inputs. |
| Route/day rollup, `OutcomesReconcile`, `HasUnknownCoverage`, `AggregatedTransportFactSummary` | `services/mailer/src/Mailer.Application/Usage/TransportHealthRollup.cs` (`MLR-0178`) | Aggregates `DeliveryEvent` and `TransportUsageFact` records; propagates `null` billing/effort when any constituent fact is unknown or mixes `BillingUnitBasis`. |
| Algebraic TCO formula, `UnitCost_remote`, break-even expression | `autopilot/projects/mailer/backend/operations/TransportCostModel.md` (`MLR-0179`) | Defines $\text{TCO}_r(T)$, $\text{UnitCost}_{\text{remote}, r}(T)$, and parametric break-even $V^*$ while separating measured facts, assumptions, and missing inputs. |
| Transport boundary, neutral ports, `RouteVersionId`, pause/failback rules | `autopilot/projects/mailer/docs/CORE_CONTRACT.md`, `autopilot/projects/mailer/backend/architecture/ADR-001-TransportBoundary.md` | Enforces adapter isolation, `RouteVersionId` immutability, `Unknown` quarantine on ambiguous handoffs, and safe future-only route switching. |
| Proprietary/direct MTA egress, PTR, SPF/DKIM/DMARC, FBL, warm-up prerequisites | `autopilot/projects/mailer/backend/architecture/ProprietaryMtaProtocol.md` (Section 7) | Lists open prerequisites: public DNS/MX, SSRF/private-IP egress guards, static IPs, rDNS/PTR, SPF/DKIM/DMARC, FBL/warm-up schedules, and `ExpiresAt` expiry handling. |
| Operational ownership comparison & gated economic/warm-up scope | `autopilot/projects/mailer/agent-packages/gated/mlr-0219.md`, `mlr-0220.md`, `mlr-0221.md` | Defines downstream gated deliverables (`MtaOptionAnalysis.md`, `SelfHostEconomicGate.md`, `DedicatedIpWarmup.md`) held under `G4_SIGNOFF; SELFHOST_LAB`. |

---

## 3. Observed Inputs vs. Scenario Assumptions vs. Missing Evidence

### 3.1 Observed Inputs (Verified in Local Repository Scope)

- **Usage & Health Data Model (`MLR-0178`):** `TransportUsageFact`, `BillingUnitBasis`, `TransportEffort`, `RouteCostInput`, `RouteHealthSummary`, `TransportHealthRollupResult`, and `AggregatedTransportFactSummary` are implemented and verified with synthetic/in-memory fixtures (`services/mailer/tests/Mailer.Tests/TransportHealthTests.cs`).
- **TCO Algebraic Structure (`MLR-0179`):** `TransportCostModel.md` establishes the five-term $\text{TCO}_r(T)$ decomposition ($C_{\text{bill}}, C_{\text{infra}}, C_{\text{ops}}, C_{\text{abuse}}, C_{\text{support}}$) and $\text{UnitCost}_{\text{remote}, r}(T)$.
- **Protocol & Routing Invariants:** `CORE_CONTRACT.md` and `ProprietaryMtaProtocol.md` define `AcceptedByTransport` vs. `RemoteAccepted`, `Unknown` quarantine for ambiguous `CommitPending` handoffs, pre-session `ExpiresAt` checks, and future-unsent-only route failback.

### 3.2 Scenario Assumptions (Symbolic Only — Not Observed Facts)

All cost comparisons in Section 5 use symbolic parameters:
- **Volume & delivery ratio:** $V$ (`BilledUnits`), $\alpha_r = \frac{\text{RemoteAcceptedCount}_r}{\text{AcceptedCount}_r} \in (0, 1]$ (remote acceptance ratio), and retry multiplier $\rho_r \ge 1$ when `BillingUnitBasis == DispatchAttempts`.
- **Tariffs & fixed fees:** Managed variable rate $p_A$, managed fixed fee $F_A$, self-host base infra $F_B$, dedicated IP unit lease $c_{\text{ip}}$, and IP count $N_{\text{IP}}$.
- **Labor & incident parameters:** Loaded hourly ops/SRE rate $r_{\text{ops}}$, baseline ops hours $H_{\text{base}}$, incident hours $H_{\text{incident}}$, and remediation cost per abuse/blocklist event $c_{\text{remed}}$.

### 3.3 Missing Provider and Host Evidence (Required Before Selection or Warm-Up)

| Domain | Missing Evidence | Why Local Scope Cannot Supply It |
|---|---|---|
| **Provider Billing** | Actual incumbent (SendGrid) and managed relay (AWS SES) invoices, volume-tier schedules, dedicated-IP pricing, and reconciliation (`MLR-0156`). | No live provider accounts, billing APIs, or production invoices exist in `MAILER_LOCAL_PARALLEL_BACKLOG`. |
| **Host & Network** | Actual VM/container compute, disk/IOPS for spool, egress bandwidth pricing, static IP allocation quotes, and ASN reputation history. | No cloud/host provisioning or external network egress is permitted locally. |
| **IP / PTR & DNS** | Verified rDNS/PTR record control, `EHLO` banner alignment, SPF/DKIM/DMARC production records, and ISP FBL enrollment confirmations. | Live DNS writes and external MX interactions are prohibited in local scope. |
| **Staffing & On-Call** | Measured engineering/SRE hours for MTA patching, key rotation, queue triage, and 24/7 on-call rotation; loaded hourly labor rate $r_{\text{ops}}$. | No operational time-tracking or on-call logs exist in this local lane. |
| **Queue Age & Throughput** | Observed MX deferral distributions (`DelayCount`), queue-age percentiles (p50/p95/p99), and expiry rate (`ExpiresAt` -> `PolicyBlocked`) under real MX throttling. | Local tests use `ScriptedSmtpFixture` on `127.0.0.1` (`ProprietaryMtaProtocol.md`), not live destination MXs. |
| **Backups & DR** | Measured backup/restore RPO/RTO for spool state, `EventLedger`, `DeliveryEvent` logs, and DKIM private keys; storage and drill labor cost. | No production/lab persistence backup pipeline or restore drill has been executed. |
| **Abuse & Reputation** | Real-world `ComplaintRate`, `BounceCount`, blocklist/delisting frequency ($N_{\text{blocklist}}$), and ISP throttling recovery times. | `ComplaintRate` is only exercised on synthetic fixtures in `TransportHealthTests.cs`. |

---

## 4. Input Matrix (Operations, IP/PTR, Abuse, Staffing, Queue Age, Backups, Reputation)

| Dimension | Required Decision Inputs | `MLR-0178` / `MLR-0179` Linkage | Evidence Status | Symbolic Variable(s) |
|---|---|---|---|---|
| **1. Operations** | Host OS/MTA patching cadence, TLS/MTA-STS/DANE cert & DKIM key rotation effort, monitoring/alerting infra, and `Unknown` quarantine investigation hours. | `TransportEffort.OpsEffortUnits`, `InfraEffortUnits`; `UnknownOutcomeCount` | **Missing** (contract-only in `ProprietaryMtaProtocol.md`) | $F_{\text{mon}}, H_{\text{maint}}, H_{\text{quarantine}}$ |
| **2. IP / PTR** | Dedicated static IP count, IP lease/ASN cost, forward/reverse (`PTR`) DNS alignment verification, IP warm-up pool size, and cold-IP replacement lead time. | Not modeled as fields in `TransportUsageFact`; captured externally per `RouteVersionId` | **Missing** (no DNS/IP ownership in local lane) | $N_{\text{IP}}, c_{\text{ip}}, T_{\text{rewarm}}$ |
| **3. Abuse** | Spam/phishing complaint triage hours, ISP Feedback Loop (FBL) ingestion load, compromised-tenant suspension/rate-limit actions, and delisting remediation effort. | `ComplaintCount`, `PolicyBlockedCount`, `C_abuse` in `TransportCostModel.md` | **Missing** (no live FBL or abuse incidents) | $N_{\text{abuse}}, H_{\text{triage}}, c_{\text{remed}}$ |
| **4. Staffing** | Baseline weekly/monthly SRE & deliverability engineering hours, 24/7 on-call coverage floor, escalation depth, and loaded hourly rate. | `TransportEffort.OpsEffortUnits`, `C_ops` in `TransportCostModel.md` | **Missing** (no staffing logs or rate card) | $r_{\text{ops}}, H_{\text{base}}, H_{\text{oncall}}$ |
| **5. Queue Age** | Spool depth & disk IOPS under MX deferrals, p95/p99 queue age, retry cap exhaustion (`NotAcceptedTransientCount`), and messages expiring before delivery (`ExpiresAt`). | `DelayCount`, `NotAcceptedTransientCount`, `PolicyBlockedCount` | **Missing** (loopback fixtures only; no MX throttling data) | $Q_{\text{p95}}, D_{\text{spool}}, L_{\text{expired}}$ |
| **6. Backups** | Spool/outbox/ledger snapshot frequency, encrypted off-host backup storage, DKIM key escrow/backup, and periodic restore drill hours (RPO/RTO). | External to `TransportUsageFact`; impacts `HasUnknownCoverage` on data loss | **Missing** (no backup/restore drill executed) | $C_{\text{backup}}, H_{\text{drill}}, \text{RPO}, \text{RTO}$ |
| **7. Reputation** | `ComplaintRate` trend, hard/soft `BounceCount` rate, blocklist hit count, and effective remote acceptance ratio $\alpha_r = \text{RemoteAcceptedCount} / \text{AcceptedCount}$. | `ComplaintRate`, `BounceCount`, `RemoteAcceptedCount`, `AcceptedCount` | **Missing** (`ComplaintRate` synthetic-only; `null` when `AcceptedCount == 0`) | $\alpha_r, \text{ComplaintRate}_r, N_{\text{blocklist}}$ |

---

## 5. Symbolic Cost Scenarios

Consistent with `TransportCostModel.md` (`MLR-0179`), total cost $\text{TCO}_r(T)$ over window $T$ is defined **only when all constituent inputs are non-null**; otherwise the scenario output is `Unknown` (`null`):

$$\text{TCO}_r(T) = C_{\text{bill}, r}(T) + C_{\text{infra}, r}(T) + C_{\text{ops}, r}(T) + C_{\text{abuse}, r}(T) + C_{\text{support}, r}(T)$$

$$\text{UnitCost}_{\text{remote}, r}(T) = \frac{\text{TCO}_r(T)}{\text{RemoteAcceptedCount}_r(T)} \quad (\text{defined only when } \text{RemoteAcceptedCount}_r(T) > 0)$$

### 5.1 Scenario Definitions (Symbolic Only)

| Scenario | Description | Symbolic Cost Structure | Key Trade-Offs |
|---|---|---|---|
| **A: Managed Relay Baseline** (e.g., SES / Incumbent) | Provider owns MTA, egress IPs, FBL plumbing, and base deliverability; Mailer owns app integration & domain auth. | $C_{\text{bill}, A} = F_A + p_A \cdot V + N_{\text{IP}, A} \cdot c_{\text{ip}, A}$<br>$C_{\text{ops}, A} = r_{\text{ops}} \cdot H_{\text{base}, A}$<br>$C_{\text{infra}, A} \approx 0$ (beyond app/DB) | Variable-dominant ($p_A \cdot V$); minimal fixed staffing/backup/PTR overhead; optional dedicated-IP lease adds fixed floor. |
| **B1: Self-Host Single-IP / Minimal Lab** | Single isolated MTA host + 1 static IP/PTR; minimal redundancy; business-hours or shared on-call. | $C_{\text{infra}, B1} = F_{\text{host}} + c_{\text{ip}, B} + C_{\text{egress}}(V) + C_{\text{backup}, B1}$<br>$C_{\text{ops}, B1} = r_{\text{ops}} \cdot (H_{\text{base}, B1} + H_{\text{maint}} + H_{\text{incident}})$<br>$C_{\text{abuse}, B1} = c_{\text{remed}} \cdot N_{\text{abuse}} + \text{Penalty}_{\text{rep}}$ | Lower variable per-message fee ($p_B \approx C_{\text{egress}}/V$), but single-IP blast radius: one blocklist event drops $\alpha_{B1}$ to near zero until delisted. |
| **B2: Self-Host Multi-IP / Redundant Production-Grade** | $\ge 2$ static IPs with warm-up pools, redundant spool/storage, automated encrypted backups, and 24/7 on-call staffing. | $C_{\text{infra}, B2} = F_{\text{ha\_host}} + N_{\text{IP}} \cdot c_{\text{ip}, B} + C_{\text{egress}}(V) + C_{\text{backup}, B2}$<br>$C_{\text{ops}, B2} = r_{\text{ops}} \cdot (H_{\text{base}, B2} + H_{\text{oncall}} + H_{\text{drill}} + H_{\text{incident}})$<br>$C_{\text{abuse}, B2} = c_{\text{remed}} \cdot N_{\text{abuse}} + \text{Penalty}_{\text{rep}}$ | Higher fixed floor ($H_{\text{oncall}} + F_{\text{ha\_host}} + C_{\text{backup}, B2}$); mitigates single-IP failure only if warm-up & PTR/SPF/DKIM hygiene are maintained. |

### 5.2 Symbolic Break-Even Condition

Comparing Scenario $A$ against self-host Scenario $B \in \{B1, B2\}$ at equal remote acceptance ($\alpha_A = \alpha_B$) and common `BillingUnitBasis`:

$$V^* = \frac{\Delta F_{\text{fixed}} + \Delta C_{\text{infra\_fixed}} + \Delta C_{\text{ops}} + \Delta C_{\text{abuse}} + \Delta C_{\text{backup}}}{p_A - p_{\text{egress}, B}}$$

- If $p_A \le p_{\text{egress}, B}$ or the numerator $\le 0$ (e.g., $\Delta C_{\text{ops}}$ exceeds variable savings), **no volume break-even exists** under those parameters.
- When $\alpha_B < \alpha_A$ due to reputation or queue-age expiry, effective cost must be compared via $\text{UnitCost}_{\text{remote}, B}(T)$ rather than raw $V$, because lost remote deliveries inflate cost per delivered message by $1 / \alpha_B$.

---

## 6. Sensitivity Analysis Across All Seven Dimensions

| Dimension | Sensitivity Driver | Symbolic Effect on $\text{TCO}_B$ / $\text{UnitCost}_{\text{remote}, B}$ | Decision Implication |
|---|---|---|---|
| **1. Operations** | Unplanned patching, TLS/DKIM rotation errors, or `UnknownOutcomeCount` quarantine triage ($H_{\text{quarantine}}$) | $+\Delta H_{\text{ops}} \cdot r_{\text{ops}}$ shifts $V^*$ upward by $\frac{\Delta H_{\text{ops}} \cdot r_{\text{ops}}}{p_A - p_{\text{egress}, B}}$. | Automation and clean `CommitPending` / `Unknown` handling must be proven before scaling volume. |
| **2. IP / PTR** | Missing/mismatched `PTR` or sudden IP blocklisting requiring replacement & re-warm-up ($T_{\text{rewarm}}$) | Temporary drop in $\alpha_B$ and throughput cap; forces failover volume back onto Route $A$ at rate $p_A$ while fixed $C_{\text{infra}, B}$ still accrues. | Single-IP self-host ($B1$) has no isolation; multi-IP ($B2$) multiplies $c_{\text{ip}}$ and warm-up effort. |
| **3. Abuse** | Elevated `ComplaintCount` or FBL backlog ($N_{\text{abuse}}$) | Direct cost $+c_{\text{remed}} \cdot N_{\text{abuse}} + r_{\text{ops}} \cdot H_{\text{triage}}$, plus indirect reputation penalty. | One uncontained tenant/stream can erase months of nominal per-message savings. |
| **4. Staffing** | 24/7 on-call floor ($H_{\text{oncall}}$) and loaded labor rate ($r_{\text{ops}}$) | Fixed labor step-function $r_{\text{ops}} \cdot H_{\text{oncall}}$ dominates TCO at low-to-medium volume $V$. | Self-hosting is structurally uneconomic unless existing SRE capacity absorbs $H_{\text{oncall}}$ without degrading other services. |
| **5. Queue Age** | Destination MX deferrals (`DelayCount`) inflating spool depth and pushing messages past `ExpiresAt` | Expired messages fail closed (`PolicyBlocked` / expired), reducing `RemoteAcceptedCount` ($\alpha_B \downarrow$) while `InfraEffortUnits` and `OpsEffortUnits` rise. | Queue-age SLAs and MX-specific concurrency/tarpit limits are required inputs before any live test. |
| **6. Backups** | Backup storage growth ($C_{\text{backup}}$), restore drill time ($H_{\text{drill}}$), or RPO loss of spool/ledger state | Data loss breaks `OutcomesReconcile` and increases `HasUnknownCoverage` / `UnknownOutcomeCount`, blocking safe retries under `CORE_CONTRACT.md`. | Unbacked-up or untested spool/DKIM escrow is a hard operational blocker, not a cost-saving lever. |
| **7. Reputation** | Drift in `ComplaintRate` or `BounceCount` causing ISP throttling or blocklisting | $\text{UnitCost}_{\text{remote}, B} = \frac{\text{TCO}_B}{\alpha_B \cdot \text{AcceptedCount}_B}$ increases hyperbolically as $\alpha_B \to 0$. | Never evaluate TCO on `AcceptedCount` alone; always normalize by `RemoteAcceptedCount`. |

---

## 7. Dedicated-IP Warm-Up Approval and Abort Criteria

These criteria govern any **future, separately authorized** dedicated-IP warm-up (`MLR-0221`). They do **not** authorize warm-up, spend, or live mail in `MLR-0312`.

### 7.1 Pre-Approval Criteria (All Required Before Warm-Up Begins)

1. **Explicit Human & Governance Gates:** Written owner/sponsor sign-off for `G4_SIGNOFF`, `SELFHOST_LAB`, and (where applicable) `G6_DECISION` / `EXTERNAL_ACTIVATION` per `CORE_CONTRACT.md` and `mlr-0221.md`.
2. **Verified Network & DNS Ownership:** Static IP(s) owned/assigned under approved account; forward A/AAAA and reverse `PTR` records verified to match the `EHLO` hostname; `SPF`, `DKIM`, and `DMARC` alignment verified in read-only DNS checks.
3. **Zero Open-Relay & Egress Controls:** Private-IP/SSRF egress guard verified, no open relay, TLS/certificate policy configured, and secrets kept in composition-root secret references (`ADR-001-TransportBoundary.md`).
4. **Route Isolation & Failback Readiness:** Dedicated warm-up bound to an explicit immutable `RouteVersionId` for a constrained cohort; healthy fallback route verified and ready to receive *future unsent* attempts on pause (`CORE_CONTRACT.md`).
5. **Measured Baseline & Telemetry Ready:** `TransportUsageFact` / `TransportHealthRollup` recording `AcceptedCount`, `RemoteAcceptedCount`, `DelayCount`, `BounceCount`, `ComplaintCount`, `UnknownOutcomeCount`, and queue age without `HasUnknownCoverage` gaps; backup/restore drill passed.

### 7.2 Abort / Immediate Pause Criteria (During Approved Warm-Up)

Trigger immediate route pause and abort warm-up escalation if **any** of the following occur:
1. **Reputation / Complaint Breach:** `ComplaintRate` exceeds the approved warm-up threshold (with `AcceptedCount > 0`; `null` `ComplaintRate` is treated as unmeasured, never safe), or any FBL/ISP warning or blocklist listing occurs.
2. **Bounce / Deferral Spike:** `BounceCount`, `NotAcceptedPermanentCount`, or `DelayCount` exceeds approved per-MX thresholds, or remote MXs return `PTR`/rDNS, `SPF`/`DKIM`/`DMARC`, or reputation-based `4xx`/`5xx` rejections.
3. **Queue Age / Expiry Breach:** Queue age exceeds the approved SLA or messages approach `ExpiresAt` expiry (`PolicyBlocked`), indicating inability to drain at the current warm-up rate.
4. **Ambiguous Outcome / Spool Integrity Breach:** `UnknownOutcomeCount` (`CommitPending` disconnects) spikes above threshold, `OutcomesReconcile` fails, or spool/backup health degrades.
5. **Staffing / Security Anomaly:** On-call coverage falls below minimum, unexpected egress/auth errors appear, or any credential/open-relay anomaly is suspected.

**Mandatory Abort Action:** Pause the warm-up `RouteVersionId` immediately, drain only already-admitted safe in-flight attempts (never blind-resend `Unknown` attempts and never dual-send), and route **only future unsent attempts** to the verified fallback route per `CORE_CONTRACT.md`.

---

## 8. Verification and Evidence Record

- **Scope:** Only `autopilot/projects/mailer/backend/architecture/SelfHostCostScenarioDraft.md` (no application code, runtime registration, `Program.cs` wiring, or deployment config modified).
- **Predecessor & Reference Checks:**
  - `MLR-0178` (`Done`, commit `e679c0f449c48a1c29fc44ac950b858818328511`) inspected via `TransportUsageFact.cs` and `TransportHealthRollup.cs`.
  - `MLR-0179` (`Done`) inspected via `TransportCostModel.md`.
  - `MLR-0219`, `MLR-0220`, `MLR-0221`, `CORE_CONTRACT.md`, `ADR-001-TransportBoundary.md`, and `ProprietaryMtaProtocol.md` inspected directly in the repository.
- **Verification Commands Run:**
  - `git diff --check` and staged secret scan (`gitleaks protect --staged --redact --verbose`) run on the scoped commit (see submission evidence for exact outputs and exit codes).
- **Untested / Missing Conditions:**
  - No live email, AWS SES/SendGrid calls, DNS/PTR writes, static-IP purchases, or external MTA installations were executed.
  - All provider tariffs, host/egress costs, staffing hours, queue-age distributions, backup timings, and reputation metrics remain **missing external evidence** pending `MLR-0219` / `MLR-0220` / `MLR-0221` / `MLR-0234`.
