# Approved SES Access Request Record (MLR-0114)

- **Story:** `MLR-0114` — Record approved SES access request (Parent V3: `04.01`, unit `1/2`, Priority `P0`, Wave `W2`, Role `A03`).
- **Gate:** `AWS_ACCESS_REQUEST_MLR_0114_0115`
- **Artifact Scope:** `autopilot/projects/mailer/backend/evidence/SesAccessRequest.md` (this file only; no application source, infrastructure, DNS, or ledger edits).
- **Status Boundary:** Local receipt scope only. Records the owner-approved **pending** SES production-access request submission (`Under review`, **not** granted) and prior sandbox quota. Recording the subsequent granted production-access outcome belongs strictly to `MLR-0115` (`autopilot/projects/mailer/backend/evidence/SesAccessGranted.md`) after `MLR-0114` is independently accepted `Done`.

---

## 1. Verified Source, Decision & Predecessor References

| Reference | Role | Verified Status / Hash |
| --- | --- | --- |
| [ses-mumbai-access-evidence-20261228.md](../../governance/decisions/ses-mumbai-access-evidence-20261228.md) | Owner-approved Mumbai SES access evidence and continuation authorization | SHA-256 `fc32b33258af3f37ee856c1c456e4a4f18b0d478eb928d154dafdaf9d6a820f1` |
| `MLR-0005` — [SenderIdentityRisks.md](../discovery/SenderIdentityRisks.md) | Brand sender identity and DNS alignment discovery (`visionscan.tech` had no public SPF/DMARC/MX at discovery) | `Done` (hard dependency) |
| `MLR-0007` — [RegionDecision.md](../discovery/RegionDecision.md) | Owner-approved `ap-south-1` (Mumbai) Amazon SES v2 decision and sandbox baseline | `Done` (hard dependency) |
| `MLR-0113` — [SeedApprovalPlan.md](../operations/SeedApprovalPlan.md) | Controlled seed request and approval checklist (`LOCAL_ENTRY`, no live send authorized) | `Done` (hard dependency) |
| [CORE_CONTRACT.md](../../docs/CORE_CONTRACT.md) | Local fake/mocked SES only; no real AWS calls, credentials, or DNS writes | Contract baseline |

---

## 2. Approved SES Production-Access Request Details

Per [ses-mumbai-access-evidence-20261228.md](../../governance/decisions/ses-mumbai-access-evidence-20261228.md):

| Field | Recorded Value |
| --- | --- |
| **Approving Owner & Date** | Saransh Dwivedi, `28 December 2026` |
| **Target Account** | Coefficiant AWS account (exact numeric `<ACCOUNT_ID>` not printed in the governance evidence file and not queried locally) |
| **Approved Region** | Asia Pacific (Mumbai), `ap-south-1` |
| **Request Type** | Transactional Amazon SES production-access request |
| **Website URL** | `https://visionscan.tech` |
| **Contact Language** | English |
| **Additional Contact** | `support@visionscan.tech` |
| **Feedback Monitoring** | Owner confirmed monitoring of the verified Coefficiant feedback inbox |
| **Console Submission Status** | Confirmed submitted; SES console showed **`Under review`** (pending, **not** granted) |
| **Quota at Submission (Prior Sandbox)** | `200` emails per `24` hours; `1` email per second |
| **Support Case Reference** | [AWS Support case 179846791800509](https://console.aws.amazon.com/support/home#/case/?displayId=179846791800509&language=en) |
| **SES Console Reference** | [Mumbai SES console](https://ap-south-1.console.aws.amazon.com/ses/home?region=ap-south-1#/get-set-up) |

---

## 3. Authority, Paid-Resource & Gate Boundaries

- **Pending, not granted:** This artifact records only the approved production-access request submission (`Under review`) and its prior sandbox quota (`200` emails per `24` hours, `1` per second). It does **not** record or claim production-access grant (which is scoped to `MLR-0115`).
- **No paid resource request without authority:** No paid AWS resource, dedicated IP, billing plan change, provisioning, DNS write, production send, pilot activation, or automated feedback configuration was requested or authorized here.
- **No live AWS/provider calls:** No AWS CLI, SDK, or console API calls were executed during this local evidence story. Any provider changes retain their separate owner approvals.

---

## 4. Untested Conditions & Known Gaps

- **Local receipt scope only:** The AWS Support case URL, Mumbai SES console URL, submission fields, and `Under review` / sandbox quota state are recorded from the owner-supplied governance evidence file (`ses-mumbai-access-evidence-20261228.md`) and were **not** live-queried against AWS.
- **Unprinted account identifier:** The exact numeric AWS `<ACCOUNT_ID>` is not present in `ses-mumbai-access-evidence-20261228.md` and remains unprinted here.
- **No application or .NET build/test impact:** This story modifies only `autopilot/projects/mailer/backend/evidence/SesAccessRequest.md`; no `.NET` source or test files were added or changed.
