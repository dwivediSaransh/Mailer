# Mailer Canary Stop and Rollback Safety Plan

**Story:** `MLR-0009` — Approve canary stop and rollback criteria (Parent V3: `00.04`, unit 2/2, Wave `W0`, Role `A04`).
**Status:** Local discovery artifact for independent matching-commit review. Grants no live provider, app, recipient, or production approval.

## 1. Decision Provenance and Scope

This safety plan records the owner-approved local canary stop and rollback decision from [local-retention-canary-20261227.md](../../governance/decisions/local-retention-canary-20261227.md) (recorded at `2026-12-27T16:41:42.022114+00:00`, commit `7c954293dcff8d6b465598a79cc86060afa240f4`, approved draft SHA256 `3bf8cc45af6f380c26e8c2ebceb8c2fd24f888a149c0662f71b11f7a0d3fd10d`):

- **Owner approval:** “Approve both decisions as drafted for local-only work”
- **Authorized gates:** `DISCOVERY_OWNER`, `LOCAL_DISCOVERY_MLR_0009_20261227`
- **Hard dependency:** `MLR-0008` ([DataClassification.md](DataClassification.md), independently `Done`)
- **Invariants:** [CORE_CONTRACT.md](../../docs/CORE_CONTRACT.md) — synthetic `.invalid` fixtures only for local work; fake or injected mocked transport only; no live email, AWS, DNS, or production changes; no raw email content, secrets, or real addresses in artifacts, logs, or evidence.

## 2. Approved Canary Scope and Recipient Policy (Decision B — MLR-0009)

### 2.1 Local Rehearsal Scope and Recipient Policy

- **Traffic & route scope:** Rehearse **one synthetic, non-security transactional route** on **one test tenant and stream**, using **one pinned route version**, an **immutable template**, and **fake transport**.
- **Synthetic recipient allowlist:** Up to **three synthetic `.invalid` slots** (for example `slot-1@canary-rehearsal.invalid`, `slot-2@canary-rehearsal.invalid`, `slot-3@canary-rehearsal.invalid`). No real recipient addresses are permitted in local work.
- **Volume, rate, and expiry caps:**
  - **10 messages** maximum per run
  - **1 message per slot per scenario**
  - **1 message/second** maximum dispatch rate
  - **15-minute** message expiry
- **Required policy & admission checks:** Use the normal authorization, suppression, quota, and idempotency checks (`CORE_CONTRACT.md`).

### 2.2 Separate Controlled Pilot and Exclusions

- **Later separately authorized controlled pilot:** Requires **individually consented internal operator slots stored outside source**, plus an **approved route, template, and app flag** under their own separate owner gates.
- **Explicit exclusions:** Customer addresses, marketing, OTP/reset/verification mail, and attachments are outside this decision. **No actual brand or live cohort is selected.**

## 3. Immediate Stop Criteria and Pass Window

### 3.1 Immediate Stop Conditions

**Stop immediately** on any of the following conditions:

1. Any **wrong recipient, wrong tenant, or wrong route**.
2. Any **unauthorized or duplicate handoff**.
3. Any **suppressed-recipient handoff**.
4. Any **scope leak**.
5. Any **unexpected bounce or complaint**.
6. Any **`Unknown` outcome**.
7. Any **new feedback DLQ entry**.
8. Any **inability to prove exclusive dispatch**.
9. **Missing expected feedback:** expected feedback is missing **300 seconds** after acceptance.
10. **Existing Sev-1/Sev-2 threshold reached:** the scope reaches an existing Sev-1 or Sev-2 queue or feedback threshold. The existing queue-age threshold is **p95 above 300 seconds for 5 minutes** (matching `MLR-ALERT-QUEUE-AGE` in [IncidentRunbook.md](../operations/IncidentRunbook.md)).

### 3.2 Rehearsal Clock and Window Pass Condition

- **Test clock:** Local rehearsal may drive time with a test clock.
- **Pass condition:** The canary window passes **only** when **every synthetic slot reconciles** and **no stop condition fires**.

## 4. Rollback Ownership, Authority, and Steps

### 4.1 Owners and Operational Roles

| Role | Assigned Owner / Role | Responsibility |
| --- | --- | --- |
| Accountable stop, rollback, and restart owner | **Saransh Dwivedi** | Accountable for stop, rollback, evidence review, and restart decisions (restart requires a separately recorded owner decision). |
| Dispatch handling (when assigned) | `backend-oncall` | Handles dispatch containment, lease/attempt reconciliation, and route-pause execution. |
| Feedback handling (when assigned) | `platform-ops` | Handles feedback consumer, scoped ledger, and DLQ evidence inspection. |

### 4.2 Rollback Steps and Invariants

The operator can **halt the affected scope immediately**. Execute the following steps in order:

1. **Pause and disable:** Pause new admission and disable the canary flag. (Per `CORE_CONTRACT.md`, a pause stops new admission; it does not recall an already-accepted handoff.)
2. **Reconcile durable state:** Reconcile durable attempt, quota, and queue evidence, and keep old-route callbacks active.
3. **Preserve Accepted and quarantine Unknown:** Preserve `Accepted` records and quarantine `Unknown` records with **no resend, failover, or route rewrite**.
4. **Verify exclusive route before any re-enable:** Re-enable **only the previously verified, exclusive route** for **new or provably unsent in-scope work** after the owner reviews evidence. **Keep pause in place if route identity cannot be verified.**
5. **Record rollback audit:** Record **actor, scope, before/after route versions, decision time, redacted counts, and evidence**.
6. **Restart gate:** Restart requires a **separately recorded owner decision**.

## 5. Parent V3 `00.04` Completion Boundary Check

Reviewing actual preceding child `MLR-0008` ([DataClassification.md](DataClassification.md), independently `Done`) and this `MLR-0009` artifact against Parent V3 `00.04` acceptance:

| V3 `00.04` Acceptance Requirement | Source / Status |
| --- | --- |
| Data classes recorded | `MLR-0008` ([DataClassification.md](DataClassification.md) §2): 5 data classes recorded with classification and handling rules. |
| Legal / privacy review tasks recorded | `MLR-0008` ([DataClassification.md](DataClassification.md) §3): 5 pending privacy & legal review tasks recorded under owner Saransh Dwivedi. |
| Retention rules recorded | `MLR-0008` ([DataClassification.md](DataClassification.md) §2): 7-day post-settled-terminal payload expiry, 90-day routine telemetry/audit review, 24-hour intake key window, 90-day suppression necessity review with no auto-expiry, backup/restore boundaries preserved. |
| Approved pilot recipient policy recorded | `MLR-0009` (this artifact §2): local synthetic `.invalid` allowlist (max 3 slots, 10 messages/run, 1/slot/scenario, 1 msg/sec, 15m expiry); separate controlled-pilot requirements and exclusions recorded. |
| Rollback owners and criteria recorded | `MLR-0009` (this artifact §§3–4): immediate stop criteria, 300s feedback timeout, p95 > 300s for 5m queue-age threshold, owner Saransh Dwivedi, `backend-oncall` / `platform-ops`, rollback steps, and separate restart approval. |

## 6. Pending Human Reviews and Separate Gates

The following human approvals and gates remain **Pending** and are **not** satisfied by this local discovery record:

1. **Controlled pilot recipient consent and external slot storage** (owner: Saransh Dwivedi — *Pending*; individually consented internal operator slots stored outside source required before any controlled pilot).
2. **Approved route, immutable template, and app feature flag** for any live or controlled pilot (owner: Saransh Dwivedi — *Pending*).
3. **Live provider (SES), DNS, app integration, and production approvals** — separate gates outside `LOCAL_DISCOVERY_MLR_0009_20261227`.
4. **Canary restart decision** after any stop or rollback — requires a separately recorded owner decision.

## 7. References

- [Owner decision record](../../governance/decisions/local-retention-canary-20261227.md)
- [MLR-0008 Data Classification](DataClassification.md)
- [Core contract](../../docs/CORE_CONTRACT.md)
- [App owner confirmations](AppOwnerConfirmations.md)
- [Incident runbook](../operations/IncidentRunbook.md)
- [Route migration runbook](../operations/RouteMigrationRunbook.md)
- [Seed approval plan](../operations/SeedApprovalPlan.md)
