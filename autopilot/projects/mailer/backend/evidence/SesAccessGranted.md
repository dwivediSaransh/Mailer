# Granted SES Production Access & Quota Record (MLR-0115)

- **Story:** `MLR-0115` — Record actual production access and quota proof (Parent V3: `04.01`, unit `2/2`, Priority `P0`, Wave `W2`, Role `A03`).
- **Gate:** `AWS_ACCESS_REQUEST_MLR_0114_0115`
- **Artifact Scope:** `autopilot/projects/mailer/backend/evidence/SesAccessGranted.md` (this file only; no application source, infrastructure, DNS, or ledger edits).
- **Status Boundary:** Local receipt scope only. Records the owner-supplied, AWS-granted SES production access and regional quota in `ap-south-1` from [ses-mumbai-access-evidence-20261228.md](../../governance/decisions/ses-mumbai-access-evidence-20261228.md). No live AWS API calls, DNS writes, production sends, paid resource requests, or automated feedback configurations are performed or authorized here.

---

## 1. Verified Source, Decision & Predecessor References

| Reference | Role | Verified Status / Hash |
| --- | --- | --- |
| [ses-mumbai-access-evidence-20261228.md](../../governance/decisions/ses-mumbai-access-evidence-20261228.md) | Owner-approved Mumbai SES access evidence and continuation authorization | SHA-256 `fc32b33258af3f37ee856c1c456e4a4f18b0d478eb928d154dafdaf9d6a820f1` |
| `MLR-0114` — [SesAccessRequest.md](./SesAccessRequest.md) | Approved SES production-access request submission (`Under review`, prior sandbox `200/24h`, `1/sec`) | `Done` (hard dependency, commit `fb301b5dfc765c0c5662f7b4e973cbaf706fdae2`) |
| [CORE_CONTRACT.md](../../docs/CORE_CONTRACT.md) | Local fake/mocked SES only; no real AWS calls, credentials, or DNS writes | Contract baseline |

---

## 2. Granted SES Production Access & Quota Evidence

Per [ses-mumbai-access-evidence-20261228.md](../../governance/decisions/ses-mumbai-access-evidence-20261228.md):

| Field | Recorded Value |
| --- | --- |
| **Approving Owner & Date** | Saransh Dwivedi, `28 December 2026` |
| **Account Alias / Account** | `Coefficiant` account (exact numeric `<ACCOUNT_ID>` not printed in the governance evidence file and not queried locally) |
| **Target Region** | Asia Pacific (Mumbai), `ap-south-1` |
| **AWS Approval Notification** | `19:55 IST` approval notification confirming the account was moved out of the sandbox in `ap-south-1` |
| **Support Case Reference** | [AWS Support case 179846791800509](https://console.aws.amazon.com/support/home#/case/?displayId=179846791800509&language=en) |
| **SES Console Reference** | [Mumbai SES console](https://ap-south-1.console.aws.amazon.com/ses/home?region=ap-south-1#/get-set-up) |
| **SES Console Status** | **Production access granted** (`Coefficiant` account, **Essentials**) |
| **Granted Account Quota (`ap-south-1`)** | `50,000` emails per `24` hours; `14` emails per second (account quotas for the region; prior sandbox in `MLR-0114` was `200` per `24` hours and `1` per second) |
| **Console Screenshot Proof** | Owner-supplied matching screenshot, SHA-256 `39a6174d8076f9dbe2ea32764dc2c018fa8db27e20206150c52b8c690846bf0e` |
| **Feedback & Monitoring State** | Earlier SES mailbox simulator bounce and complaint reached the verified Coefficiant mailbox; owner supplied the manually forwarded complaint identifying the synthetic simulator recipient and Mumbai reporting address. SES console still showed **Monitoring not set up**, and the VisionScan transactional configuration set was previously observed with **zero event destinations**. |

---

## 3. Parent V3 `04.01` Roll-Up & Gate Boundaries

- **Parent V3 `04.01` Completion (`2/2`):**
  - Unit `1/2` (`MLR-0114`, `Done`, commit `fb301b5dfc765c0c5662f7b4e973cbaf706fdae2`) recorded the owner-approved production-access request submission (`Under review`, sandbox `200/24h`, `1/sec`), website `https://visionscan.tech`, additional contact `support@visionscan.tech`, and AWS Support case `179846791800509`.
  - Unit `2/2` (`MLR-0115`, this artifact) records the granted production access (`Production access granted`, `Essentials`) and regional account quotas (`50,000` emails per `24` hours, `14` per second) in `ap-south-1` for the `Coefficiant` account.
- **No paid resource or live-send authority:** AWS provisioning, DNS changes, production sends, paid resources, pilot activation, and automated feedback configuration retain their separate owner approvals and are **not** authorized or executed by this local evidence record.
- **No live AWS/provider calls:** No AWS CLI, SDK, or console API calls were executed during this story.

---

## 4. Untested Conditions & Known Gaps

- **Local receipt scope only:** The AWS Support case URL, Mumbai SES console status, granted quotas (`50,000` per `24` hours, `14` per second), and screenshot SHA-256 are recorded from `ses-mumbai-access-evidence-20261228.md` and were **not** live-queried against AWS.
- **Unprinted account identifier:** The exact numeric AWS `<ACCOUNT_ID>` is not present in `ses-mumbai-access-evidence-20261228.md` and remains unprinted here.
- **Monitoring / event destinations not configured:** The SES console showed `Monitoring not set up` and zero event destinations on the VisionScan transactional configuration set; automated feedback configuration requires separate approval.
- **No application or .NET build/test impact:** This story modifies only `autopilot/projects/mailer/backend/evidence/SesAccessGranted.md`; no `.NET` source or test files were added or changed.
