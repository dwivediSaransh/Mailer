# SES Region and Provider Decision (MLR-0007)

- **Story:** `MLR-0007` — Record region and provider decision (Parent V3: `00.03`, unit 2/2, Wave `W0`, Role `A00`).
- **Gate:** `LOCAL_SES_MUMBAI_DECISION_MLR_0007`
- **Status:** Local planning and decision record for independent matching-commit review. Grants **no** AWS account access, production access request, billing plan switch, cloud provisioning, DNS write, or live email approval.
- **Predecessor:** `MLR-0006` (`Done`, independently reviewed at commit `83518c8028df833651221284e938152328097fec`, artifact [RegionCostInputs.md](RegionCostInputs.md)).

---

## 1. Verified Sources Inspected

1. **Owner Region Approval:** [ses-mumbai-owner-decision-20261228.md](../../governance/decisions/ses-mumbai-owner-decision-20261228.md) (SHA-256 `729cd999ba20c8b97c4c07d8b878f56ee30c9c69f6b01a70f0f7c6f2cdbf0d5e`) — Recorded `2026-12-27T18:34:04.205304+00:00`: Saransh Dwivedi confirmed *“Approve Mumbai (ap-south-1) for Mailer.”*
2. **Region Comparison Input:** [ses-region-comparison-20261227.md](../../governance/decisions/ses-region-comparison-20261227.md) (SHA-256 `10906cd5abd1470882c76e5f33d559c4a9d37feff4baa19e37818c7b166bbe8e`) — Owner-referenced comparison basis.
3. **Independently Reviewed MLR-0006 Artifact:** [RegionCostInputs.md](RegionCostInputs.md) (SHA-256 `426af5fdd16ae5a51c86dcb8be45705595ecd70eef0071fc92228b8024288edb`, commit `83518c8028df833651221284e938152328097fec`).
4. **Predecessor Mail Surface & Domain Discovery:**
   - [AppMailInventory.md](AppMailInventory.md) (`MLR-0002` / `MLR-0003` Done) — Confirms surfaces `S1` (Shared personal Coefficiant), `S2` (Vision Angular SSR contact notification), and `S3` (Vision BFF identity mail), with runtime volumes, incumbent spend, and deployed provider accounts marked **Unknown**.
   - [AppOwnerConfirmations.md](AppOwnerConfirmations.md) (`MLR-0003` Done) — Confirms owner-selected planning categories and **Unknown** status for deployed provider, region, quotas, and volumes.
   - [DomainInventory.md](DomainInventory.md) (`MLR-0004` Done) — Confirms no SES DNS records are currently published.
5. **SES Setup & Core Contracts:**
   - [SesSetupPlan.md](../operations/SesSetupPlan.md) (`MLR-0112`) — Offline SES v2 configuration plan, fail-closed `Mailer.Transport.Ses` guards, and placeholder boundaries (`<ACCOUNT_ID>`, `<REGION>`, `<WORKLOAD_IDENTITY>`, `<CONFIGURATION_SET>`).
   - [CORE_CONTRACT.md](../../docs/CORE_CONTRACT.md) — Mandates local fake/mocked SES only, no real AWS calls/credentials/DNS writes, and preservation of all parent acceptance criteria.

---

## 2. Approved Region and Provider Decision

| Decision Dimension | Recorded Decision | Verification Source |
| --- | --- | --- |
| **Provider / Transport** | **Amazon SES v2 (`ses-v2`)** over HTTPS (`Mailer.Transport.Ses`) | [domain-dns-and-aws-direction-20261227.md](../../governance/decisions/domain-dns-and-aws-direction-20261227.md), [SesSetupPlan.md](../operations/SesSetupPlan.md), [RegionCostInputs.md](RegionCostInputs.md) |
| **Selected AWS Region** | **Asia Pacific (Mumbai), `ap-south-1`** | [ses-mumbai-owner-decision-20261228.md](../../governance/decisions/ses-mumbai-owner-decision-20261228.md) |
| **Route Architecture** | Single pinned `ses-v2` transactional route in `ap-south-1` with a same-region feedback path | [SesSetupPlan.md](../operations/SesSetupPlan.md), [RegionCostInputs.md](RegionCostInputs.md) |
| **Region Opt-In Status (`ap-south-1`)** | **Enabled by default** (no AWS account region opt-in required) | [RegionCostInputs.md](RegionCostInputs.md) §2 (AWS Region list) |
| **Regional Service Capabilities (`ap-south-1`)** | Supports **SES v2 HTTPS API** (`email.ap-south-1.amazonaws.com`), **direct SES SMTP submission** (`email-smtp.ap-south-1.amazonaws.com`), and **standard SES email receiving** | [RegionCostInputs.md](RegionCostInputs.md) §2 (AWS SES endpoint tables) |

### Scope of Owner Approval
The owner's approval in [ses-mumbai-owner-decision-20261228.md](../../governance/decisions/ses-mumbai-owner-decision-20261228.md) selects **`ap-south-1` (Mumbai)** for Mailer planning. It does **not** authorize AWS account access, an SES production access request (`MLR-0114`), billing plan changes, cloud resource provisioning, DNS writes, or live email sends; each requires its own separate approval and gate.

---

## 3. SES Plan, Quotas, Tenant Availability, Baseline Volume, and Incumbent Cost

Per `MLR-0007` and parent `00.03` (*"Approved region, SES plan switch/tenant availability, quotas, incumbent cost, baseline volume and provider terms recorded"*), every account-specific and cost fact below is separated into **verified public/local evidence** vs. **missing account evidence (`Unknown`)**.

| Parent `00.03` / `MLR-0007` Criterion | Verified Evidence Available Locally | Missing Account / Cost Evidence (`Unknown` / Unverified) |
| --- | --- | --- |
| **Approved region & provider** | **Verified:** Amazon SES (`ses-v2`) in **Mumbai (`ap-south-1`)** approved by owner Saransh Dwivedi on `2026-12-27T18:34:04.205304+00:00` ([ses-mumbai-owner-decision-20261228.md](../../governance/decisions/ses-mumbai-owner-decision-20261228.md)). | None for planning region selection. Separate approvals remain required for AWS access, provisioning, DNS, and live sends. |
| **Applicable SES plan & provider terms** | **Public AWS baseline only:** AWS [Amazon SES pricing](https://aws.amazon.com/ses/pricing/) lists **Essentials** (`US$0.16 / 1,000` outbound recipients, 0–10M/mo, $0.00 fixed fee; default for new and qualifying inactive account/region combinations) and **À la carte** (`US$0.10 / 1,000` outbound recipients, $0.00 fixed fee; optional features billed separately). | **Unknown:** No AWS account ID (`<ACCOUNT_ID>`) or billing export was supplied. Active SES plan (`Essentials` vs. `À la carte`), plan-switch eligibility, effective date, enterprise/discount terms, and applicable taxes (e.g., GST) are **unverified**. |
| **Account production access & regional quotas** | **Public AWS sandbox baseline only:** Documented sandbox defaults are **200 recipients per rolling 24 hours**, **1 recipient/second**, restricted to verified identities or the SES mailbox simulator ([RegionCostInputs.md](RegionCostInputs.md) §5.1). | **Unknown:** Target AWS account's sandbox vs. production status in `ap-south-1`, actual 24-hour sending quota, and actual maximum send rate per second are **unverified**. Production access request (`MLR-0114`) is separately gated (`AWS_ACCESS_REQUEST`). |
| **Tenant availability / feature readiness** | **Local contract boundary:** Mailer enforces logical tenant/app scoping in its own intake, outbox, and feedback ledger ([CORE_CONTRACT.md](../../docs/CORE_CONTRACT.md)); `ap-south-1` supports SES v2 API, direct SMTP, and standard receiving ([RegionCostInputs.md](RegionCostInputs.md) §2). | **Unknown:** Account-level SES plan-switching availability, AWS SES tenant/configuration-set readiness (`<CONFIGURATION_SET>`), verified sender identities, custom `MAIL FROM`, and feedback event destinations in `ap-south-1` are **unverified**. |
| **Baseline recipient volume** | **Hypothetical scenarios only:** `MLR-0006` computed illustrative examples at `0 / 10,000 / 100,000 / 250,000 / 1,000,000` recipients/month (`[HYPOTHETICAL]`). | **Unknown:** Actual daily, monthly, and peak-hour recipient volumes across `S1`, `S2`, and `S3` are **unmeasured** ([AppMailInventory.md](AppMailInventory.md), [RegionCostInputs.md](RegionCostInputs.md) §5.2). |
| **Incumbent provider cost** | **Code-option inventory only:** `S1`–`S3` source code references SendGrid API/SMTP or no-op fallbacks ([AppMailInventory.md](AppMailInventory.md)). | **Unknown:** Actual incumbent provider spend (SendGrid / Google Workspace / SMTP) and billing history across `S1`–`S3` were **not supplied** and remain **unverified**. |

---

## 4. Parent `00.03` Acceptance Boundary and Remaining Blockers

To preserve the parent `00.03` acceptance boundary without broadening scope or fabricating account/cost facts:

- **What this artifact completes:** Records the owner-approved **Mumbai (`ap-south-1`)** Amazon SES (`ses-v2`) region and provider decision, links and verifies the independently reviewed `MLR-0006` evidence and owner decision SHA-256 hashes, and documents the exact verified vs. unverified status of each required criterion.
- **Exact remaining blockers for full parent `00.03` account/economics sign-off:**
  1. **Missing AWS account evidence:** No approved AWS account export/readout was supplied for `<ACCOUNT_ID>` in `ap-south-1` confirming active SES plan (`Essentials` vs. `À la carte`), plan-switch/tenant availability, commercial terms, production access status, 24-hour quota, and max send rate.
  2. **Missing baseline volume & incumbent spend evidence:** No approved telemetry or billing export was supplied for `S1`, `S2`, and `S3` daily/monthly/peak recipient volume or incumbent provider cost.
  3. **Out-of-scope gated actions:** AWS account access, SES production access request (`MLR-0114` / `AWS_ACCESS_REQUEST`), billing plan switches, configuration-set/identity provisioning, DNS writes, and live email sends remain blocked behind their respective separate owner approvals.

---

## 5. Verification Record

- **Owner selection verified:** Confirmed `Approve Mumbai (ap-south-1) for Mailer.` in [ses-mumbai-owner-decision-20261228.md](../../governance/decisions/ses-mumbai-owner-decision-20261228.md) (SHA-256 `729cd999ba20c8b97c4c07d8b878f56ee30c9c69f6b01a70f0f7c6f2cdbf0d5e`).
- **Predecessor `MLR-0006` verified:** Confirmed `MLR-0006` is `Done` at commit `83518c8028df833651221284e938152328097fec` ([RegionCostInputs.md](RegionCostInputs.md), SHA-256 `426af5fdd16ae5a51c86dcb8be45705595ecd70eef0071fc92228b8024288edb`) and `ses-region-comparison-20261227.md` (SHA-256 `10906cd5abd1470882c76e5f33d559c4a9d37feff4baa19e37818c7b166bbe8e`).
- **Scope boundary:** Only `autopilot/projects/mailer/backend/discovery/RegionDecision.md` was created; no source code, backlog ledger, AWS account, DNS record, or live email configuration was touched.
