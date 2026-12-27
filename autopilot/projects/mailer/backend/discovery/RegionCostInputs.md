# SES Region Comparison and Volume/Cost Inputs (MLR-0006)

- **Story:** `MLR-0006` — Compare region and volume inputs (Parent V3: `00.03`, unit 1/2, Wave `W0`, Role `A00`).
- **Gate:** `LOCAL_SES_REGION_COMPARISON_MLR_0006`
- **Status:** Local discovery artifact for independent matching-commit review. Grants no AWS account access, region lock-in, production access request, DNS write, provisioning, or live email approval.
- **Owner Direction:** Owner confirmed AWS as the platform, stated the SES region is yet to be selected, and requested a region comparison and recommendation ([ses-region-comparison-20261227.md](../../governance/decisions/ses-region-comparison-20261227.md)).

## 1. Sources Inspected

1. [ses-region-comparison-20261227.md](../../governance/decisions/ses-region-comparison-20261227.md) — Owner-requested SES region comparison input and AWS reference links (SHA-256 `10906cd5abd1470882c76e5f33d559c4a9d37feff4baa19e37818c7b166bbe8e`).
2. [SesSetupPlan.md](../operations/SesSetupPlan.md) — Existing Mailer SES v2 offline configuration, fail-closed transport guards, and planning cost model (`MLR-0112`).
3. [AppMailInventory.md](AppMailInventory.md) — Predecessor mail surface inventory (`MLR-0002`, with `MLR-0003` independently reviewed Done), confirming three source mail surfaces (`S1` Shared personal Coefficiant, `S2` Vision SSR contact notification, `S3` Vision BFF identity mail) with runtime volumes, incumbent spend, and provider accounts marked **Unknown**.
4. Official AWS public documentation (verified against AWS General Reference, Global Infrastructure, SES Pricing, and SES Developer Guide):
   - [AWS SES endpoints and quotas](https://docs.aws.amazon.com/general/latest/gr/ses.html)
   - [AWS Regions and opt-in status](https://docs.aws.amazon.com/global-infrastructure/latest/regions/aws-regions.html)
   - [Amazon SES pricing](https://aws.amazon.com/ses/pricing/)
   - [Amazon SES service quotas](https://docs.aws.amazon.com/ses/latest/dg/quotas.html)
   - [Amazon SES production access / sandbox defaults](https://docs.aws.amazon.com/ses/latest/dg/request-production-access.html)
   - [Amazon SES regional settings](https://docs.aws.amazon.com/ses/latest/dg/regions.html)
   - [Amazon SES Mail Manager](https://docs.aws.amazon.com/ses/latest/dg/eb.html)

---

## 2. Candidate Region Comparison (Official AWS Evidence)

Mailer's existing adapter (`services/mailer/src/Mailer.Worker/TransportRegistration.cs`, `services/mailer/src/Mailer.Transport.Ses/SesClientOptions.cs`) targets **Amazon SES v2 (`ses-v2`)** over HTTPS with one pinned route and a same-region feedback path ([SesSetupPlan.md](../operations/SesSetupPlan.md)).

| Candidate Region | Region Code | Geography | Account Opt-In Status | SES v2 HTTPS API | Direct SES SMTP Submission | Standard SES Email Receiving | Conditional Fit for Mailer |
| --- | --- | --- | --- | --- | --- | --- | --- |
| **Asia Pacific (Mumbai)** | `ap-south-1` | India | **Enabled by default** (no opt-in required) | **Supported** (`email.<region>.amazonaws.com`) | **Supported** (`email-smtp.ap-south-1.amazonaws.com`) | **Supported** | **Recommended for Mailer's first transactional route.** India-based, enabled by default, supports SES v2 HTTPS API, direct SMTP submission, and standard SES receiving. |
| **Asia Pacific (Hyderabad)** | `ap-south-2` | India | **Opt-in required** (region launched after March 20, 2019; must be enabled per account) | **Supported** | **Not listed** by AWS for direct SES SMTP submission (AWS directs SMTP ingress there to Mail Manager or a supported region) | **Not listed** by AWS for standard SES email receiving | **Viable for API-only deployment** only if the Mailer worker and feedback queue are already placed in `ap-south-2` and direct SMTP / standard receiving are not needed. |
| **Asia Pacific (Singapore)** | `ap-southeast-1` | Singapore | **Enabled by default** (no opt-in required) | **Supported** | **Supported** (`email-smtp.ap-southeast-1.amazonaws.com`) | **Supported** | **Viable alternative** if the intended runtime/feedback infrastructure is already in Singapore and non-India processing location is acceptable. |

### Notes on AWS Service Capability
- **Direct SMTP vs. Mail Manager:** The "Direct SES SMTP Submission" column refers to the traditional Amazon SES SMTP sending endpoint (`email-smtp.<region>.amazonaws.com`). [AWS Mail Manager](https://docs.aws.amazon.com/ses/latest/dg/eb.html) is a separate SES capability (with its own ingress endpoints and pricing) and is not a drop-in replacement for Mailer's `ses-v2` API adapter.
- **Unmeasured runtime factors:** No application-to-SES network latency, cross-region data transfer cost, or existing AWS account/region capability was measured in this local discovery task.

---

## 3. Conditional Recommendation

**Recommendation (Pending Owner Region Selection):** Select **Asia Pacific (Mumbai), `ap-south-1`**, for Mailer's first transactional route.

- **Rationale:** `ap-south-1` provides an India-based SES region that is enabled by default (no account opt-in step), supports the SES v2 HTTPS API required by `Mailer.Transport.Ses`, and retains direct SES SMTP submission and standard SES receiving support for any future integrations.
- **Explicit Assumptions & Conditions:**
  1. **Assumes** no existing AWS SES production approval, verified domain/identity, or workload hosting constraint in another region (`ap-south-2` or `ap-southeast-1`) outweighs Mumbai's default enablement and full SES feature set.
  2. **Condition for co-location:** If the Mailer worker and feedback queue/ledger are already pinned to `ap-south-2` or `ap-southeast-1`, compare measured submission latency and cross-region transfer costs before finalizing.
  3. **Owner selection still required:** This document provides a recommendation only. The owner has not yet finalized the region selection under this ticket; recording the selected region and validating account-specific inputs belongs to **MLR-0007**.

---

## 4. Published Pricing & Illustrative Per-Recipient Scenarios

### 4.1 Published AWS SES Outbound Rates (Authoritative Public Docs)

AWS SES bills outbound email on a **per-recipient** basis (one email sent to *N* recipients counts as *N* outbound recipients). Published base outbound rates on [Amazon SES pricing](https://aws.amazon.com/ses/pricing/) do not establish a price advantage among `ap-south-1`, `ap-south-2`, and `ap-southeast-1`:

| Pricing Plan | Published Base Outbound Rate (0–10M / month) | Effective Per-Recipient Rate | Plan Eligibility / Notes (AWS Docs) |
| --- | ---: | ---: | --- |
| **Essentials** | **US$0.16** per 1,000 outbound recipients | **US$0.00016** / recipient | $0.00 monthly fixed fee. AWS states new accounts and qualifying inactive account/region combinations start on Essentials. Marginal tiers above 10M/mo: $0.14 (10M–100M), $0.11 (>100M). Bundles VDM insights and Mail Manager processing capabilities. |
| **À la carte** | **US$0.10** per 1,000 outbound recipients | **US$0.00010** / recipient | $0.00 monthly fixed fee. Traditional pay-per-use outbound rate; optional features billed separately. Accounts can switch plans in the AWS SES console subject to account eligibility. |

*Note on `SesSetupPlan.md` reconciliation:* [SesSetupPlan.md](../operations/SesSetupPlan.md) §5 used `US$0.10 per 1,000` (à la carte rate) as an illustrative planning assumption. Because AWS defaults new accounts/regions to **Essentials (`US$0.16 per 1,000`)**, both rates are shown below until the actual account plan is verified in MLR-0007.

### 4.2 Illustrative Monthly Scenarios (Hypothetical Volume — NOT a Mailer Forecast)

> [!NOTE]
> All volumes below are **hypothetical illustrative examples** (`[HYPOTHETICAL]`), not Mailer forecasts or observed production traffic. Actual Mailer volumes across surfaces `S1`, `S2`, and `S3` are **Unknown**.

| Scenario Label | Illustrative Monthly Recipients (`[HYPOTHETICAL]`) | Essentials Base Sending (`$0.16 / 1,000`) | Essentials Calculation | À la Carte Base Sending (`$0.10 / 1,000`) | À la Carte Calculation |
| --- | ---: | ---: | --- | ---: | ---: |
| Local fake/mock only | 0 | **US$0.00** | No provider calls | **US$0.00** | No provider calls |
| Low illustrative tier | 10,000 | **US$1.60** | `(10,000 / 1,000) × $0.16` | **US$1.00** | `(10,000 / 1,000) × $0.10` |
| Medium illustrative tier | 100,000 | **US$16.00** | `(100,000 / 1,000) × $0.16` | **US$10.00** | `(100,000 / 1,000) × $0.10` |
| Mid-growth illustrative tier | 250,000 | **US$40.00** | `(250,000 / 1,000) × $0.16` | **US$25.00** | `(250,000 / 1,000) × $0.10` |
| High illustrative tier | 1,000,000 | **US$160.00** | `(1,000,000 / 1,000) × $0.16` | **US$100.00** | `(1,000,000 / 1,000) × $0.10` |

### 4.3 Exclusions & Planning Assumptions (`[ASSUMPTION]`)
- **Excluded charges:** All scenarios above exclude outbound mail-data / attachment payload charges, EC2/compute data transfer, feedback infrastructure (SNS/SQS/EventBridge), optional dedicated IPs, and applicable taxes (e.g., GST).
- **Billing & quota unit:** All sizing and quota checks must use **recipients** (not API calls or logical batch count) as the unit.
- **Account plan assumption:** Confirm actual SES plan (`Essentials` vs. `À la carte`), eligibility, and effective date in the selected AWS account and region before treating either rate as a budget.

---

## 5. Documented AWS Sandbox Defaults vs. Account-Specific Unknowns

### 5.1 Documented AWS Sandbox Defaults (Public AWS Docs)
Per [Amazon SES production access](https://docs.aws.amazon.com/ses/latest/dg/request-production-access.html) and [Amazon SES service quotas](https://docs.aws.amazon.com/ses/latest/dg/quotas.html), newly created or unapproved AWS SES account/region combinations start in the **Amazon SES sandbox** with the following documented defaults:

- **24-hour sending quota:** **200 recipients** per rolling 24-hour period.
- **Maximum send rate:** **1 recipient/message per second**.
- **Recipient restriction:** Can only send to **verified email addresses/domains** or the Amazon SES mailbox simulator.
- **Independence note:** Sandbox defaults are global AWS documentation baselines and do **not** reflect whether the target AWS account already has production access or higher regional quotas.

### 5.2 Account-Specific & Operational Facts — Marked `Unknown`

No approved AWS account evidence, incumbent provider billing exports, or production telemetry was available or accessed for MLR-0006. Consistent with [AppMailInventory.md](AppMailInventory.md), the following remain **Unknown**:

| Input Category | Current Status | Notes |
| --- | --- | --- |
| **Selected AWS region** | **Unknown** (Owner decision pending for MLR-0007) | Recommendation is `ap-south-1` (Mumbai); not yet finalized under MLR-0006. |
| **AWS account ID & IAM/workload identity** | **Unknown** | No AWS account queried or accessed. |
| **SES account plan & commercial terms** | **Unknown** | Whether the target account/region is on `Essentials` ($0.16/1k), `À la carte` ($0.10/1k), or another commercial arrangement. |
| **Production access & regional sending limits** | **Unknown** | Actual 24-hour quota and max send rate in the target region (sandbox defaults apply until production access is granted). |
| **Actual Mailer daily, monthly & peak recipient volume** | **Unknown** | `S1`, `S2`, and `S3` runtime volumes and peak burst rates are unmeasured in [AppMailInventory.md](AppMailInventory.md). |
| **Incumbent mail spend** | **Unknown** | Existing SendGrid / Google Workspace / SMTP spend across `S1`–`S3` is unverified. |
| **SES verified identities & feedback destination status** | **Unknown** | DNS records in [DomainInventory.md](DomainInventory.md) show no SES records published; SES console state not queried. |

---

## 6. Evidence Required Before Completing MLR-0007

Before **MLR-0007** (final region decision and cost/quota validation) can be completed, the following evidence must be supplied and verified against the owner-selected region:

1. **Owner-approved region selection:** Explicit owner confirmation selecting the target AWS region (e.g., `ap-south-1` Mumbai) and any co-location/latency constraints for the Mailer worker and feedback queue.
2. **SES account plan & commercial terms:** Approved evidence from the target AWS account/region confirming the active SES pricing plan (`Essentials` vs. `À la carte`), effective rates, and any applicable taxes or enterprise/discount terms.
3. **Production access & regional quota evidence:** Approved evidence of current SES sandbox vs. production status, 24-hour sending quota, and maximum send rate per second in the chosen region (plus whether a production access request is required).
4. **Baseline volume & incumbent cost evidence:** Actual daily, monthly, and peak-hour recipient counts across confirmed surfaces (`S1`, `S2`, `S3`) and incumbent provider spend (or an explicit owner-confirmed baseline estimate).
5. **Required SES feature & identity availability:** Confirmation of required SES features in the chosen region (SES v2 HTTPS API, direct SMTP if needed, custom `MAIL FROM`, feedback event destinations) and alignment with the separate DNS/identity prerequisites in [DomainInventory.md](DomainInventory.md) and [SesSetupPlan.md](../operations/SesSetupPlan.md).

---

## 7. Verification Record

- **AWS references verified:** Official AWS documentation URLs for SES endpoints, region opt-in status (`ap-south-1`, `ap-south-2`, `ap-southeast-1`), SES pricing (`Essentials` $0.16/1k vs. `À la carte` $0.10/1k), and sandbox defaults (200 recipients / rolling 24h, 1/sec) were checked against current AWS documentation.
- **Per-recipient arithmetic recomputed:** Verified `10k / 100k / 250k / 1M` recipient totals at both `$0.16 / 1,000` (`$1.60 / $16.00 / $40.00 / $160.00`) and `$0.10 / 1,000` (`$1.00 / $10.00 / $25.00 / $100.00`).
- **Source & assumption labels:** Hypothetical volumes (`[HYPOTHETICAL]`), planning assumptions (`[ASSUMPTION]`), and account-specific unknowns (`Unknown`) are explicitly labeled and separated from documented AWS facts.
- **Scope boundary:** Only `autopilot/projects/mailer/backend/discovery/RegionCostInputs.md` was created; no AWS API calls, DNS writes, account changes, or live sends were performed.
