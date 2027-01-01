# VisionScan DNS and Sender Identity Preflight (MLR-0322)

- **Story:** `MLR-0322` · Reconcile VisionScan DNS and sender identity evidence (local companion to `MLR-0122`)
- **Gate:** `MAILER_LOCAL_EXTERNAL_BASELINE` ([remaining-backlog-evidence-baseline.json](../../governance/decisions/remaining-backlog-evidence-baseline.json))
- **Artifact Scope:** `autopilot/projects/mailer/backend/evidence/VisionScanDnsPreflight.md` (this file only; no DNS writes, no AWS/SES API calls, no live email sends, no application code or ledger edits)
- **Boundary:** Read-only public DNS (`Resolve-DnsName -DnsOnly`) and verification of cited local receipts/sources only. `MLR-0122` ([DnsApprovedDiff.md](./DnsApprovedDiff.md)) retains its separate `DNS_CHANGE` gate, `MLR-0121` dependency, and owner approvals.

---

## 1. Verified Inputs and Attributable Receipts

Every input below was verified against its pinned local file SHA-256 or attributable native story receipt (`HEAD` before this commit: `671a5b0f5be2592093db3d5610d285f512e955f4`).

| Input / Receipt | Role | Attributable Receipt / Commit | Verified Local File SHA-256 |
|---|---|---|---|
| `MLR-0005` — [SenderIdentityRisks.md](../discovery/SenderIdentityRisks.md) | Baseline sender identity & alignment risk discovery (`MLR-0004` baseline at `2026-12-27T18:36:25Z` / `18:36:40Z`) | `Done` · commit `504802f28520a283dfeb3f0ece76152d4b5674c6` (`claimId`: `959cdb53ad20446dace904c43551a639`) | `C8CDF38EA2FB9A6072D2B8F6D14BEA5339CF72A50722F0686799526BB8BD7F4B` |
| `MLR-0115` — [SesAccessGranted.md](./SesAccessGranted.md) | Granted `ap-south-1` SES production access (`Essentials`, `50,000` / `24h`, `14` / `sec`, case `179846791800509`) | `Done` · commit `36222b9e7f530b504ea35a4278d9e75c3516411d` (`claimId`: `2ac9865ad156410cb3a534e8c891351e`) | `B6ED538B0AF170299154EA0880F04032F92D80A13EE61D1DF431A32E407CB14F` |
| `MLR-0120` — [SesIdentityProvisioning.md](./SesIdentityProvisioning.md) | Imported SES identity `mail.visionscan.tech` & configuration set `visionscan-transactional` (`IMPORT_COMPLETE`, `IN_SYNC`), `VerifiedForSendingStatus=true`, Easy DKIM `SUCCESS` (`RSA_2048_BIT`), custom `MAIL FROM` `bounce.mail.visionscan.tech` `SUCCESS` (`REJECT_MESSAGE`) | `Done` · commit `629425189c41f0bb2a2efd6053e9b1fce64cdfcc` (`claimId`: `25148540e65a4b2996fe5f59ff50dd24`) | `15DAF473DD3C62D3E8BC5C8E3C76372BDA4F2BF5535D8F43E553CC91445AB221C` |
| [ses-mumbai-access-evidence-20261228.md](../../governance/decisions/ses-mumbai-access-evidence-20261228.md) | Owner-approved Mumbai SES access & manual Coefficiant feedback monitoring record | Owner decision (`2026-12-28`) | `FC32B33258AF3F37EE856C1C456E4A4F18B0D478EB928D154DAFDAF9D6A820F1` |
| [ses-mumbai-import-mlr-0120-20261230.md](../../governance/decisions/ses-mumbai-import-mlr-0120-20261230.md) | Owner-approved CloudFormation import (`mailer-visionscan-ses-identity`, change set `d96123ef-d910-4059-8707-f1f0d67cd72c`, template SHA-256 `852e54d8143213776db76c5dfcbe6f612c3213ed08342a84236443406fca1cf3`) | Owner decision (`2026-12-30`) | `39B22A1737A170F14D16A90BE0222F9ACA893D979611F6C14F60298468C19991` |
| [remaining-backlog-evidence-baseline.json](../../governance/decisions/remaining-backlog-evidence-baseline.json) | `MAILER_LOCAL_EXTERNAL_BASELINE` (`2026-12-31T04:58:04.885113+00:00`, `2026-12-31ReadOnlyDns` baseline) | Owner baseline (`2026-12-31`) | `760ECAB99600E3D523734E3C4719B1E1C80F6A27202531D88C141713B1598E60` |

---

## 2. Timestamped Public DNS Readback (`2026-12-31T16:22:44Z`)

All queries were executed read-only via `Resolve-DnsName -Name <host> -Type <type> -DnsOnly` at **`2026-12-31T16:22:44Z`** with zero lookup failures (no `SERVFAIL` or timeouts).

### 2.1 SES Sending Identity, Custom `MAIL FROM`, and Approved Monitoring DMARC

| Hostname | Query Type | Observed Answer / Authority | TTL | Reconciliation & Notes |
|---|---|---|---|---|
| `bounce.mail.visionscan.tech` | `MX` | `10 feedback-smtp.ap-south-1.amazonses.com` | `1799` | Matches `remaining-backlog-evidence-baseline.json` (`2026-12-31ReadOnlyDns`) and `MLR-0120` custom `MAIL FROM` in `ap-south-1`. |
| `bounce.mail.visionscan.tech` | `TXT` | `v=spf1 include:amazonses.com ~all` | `1800` | Matches `remaining-backlog-evidence-baseline.json`. Authorizes Amazon SES (`~all` softfail) for the custom `MAIL FROM` domain. |
| `_dmarc.mail.visionscan.tech` | `TXT` | `v=DMARC1; p=none` | `300` | Matches `remaining-backlog-evidence-baseline.json`. Monitoring-only (`p=none`); no `rua`/`ruf`, no explicit `adkim`/`aspf` (defaults to relaxed `r`). |
| `mail.visionscan.tech` | `MX` | No record (`SOA launch1.spaceship.net`, serial `1798476006`) | `900` (SOA) | No inbound MX published on the SES sending subdomain itself. |
| `mail.visionscan.tech` | `TXT` | No record (`SOA launch1.spaceship.net`, serial `1798476006`) | `900` (SOA) | No apex-level SPF/verification TXT published at `mail.visionscan.tech`; SPF is published on `bounce.mail.visionscan.tech`. |
| `<selector1..3>._domainkey.mail.visionscan.tech` | `CNAME` / `TXT` | **Unknown (not queried)** | — | **Explicit gap:** `MLR-0120` (`SesIdentityProvisioning.md`) records Easy DKIM `SUCCESS` (`RSA_2048_BIT`) for `mail.visionscan.tech`, but neither `SesIdentityProvisioning.md` nor `ses-mumbai-import-mlr-0120-20261230.md` prints the 3 SES-issued DKIM selector token names. Without owner-supplied selector tokens or an authorized `sesv2 get-email-identity` readback, DKIM DNS records cannot be queried without guessing. |

### 2.2 Apex Domain (`visionscan.tech`) — Distinct Gmail Receiving & Baseline Delta

Gmail receiving on the apex `visionscan.tech` is **strictly distinct** from the SES transactional sending identity `mail.visionscan.tech` and its custom `MAIL FROM` `bounce.mail.visionscan.tech`.

| Hostname | Query Type | Observed Answer / Error | TTL | Reconciliation & Notes |
|---|---|---|---|---|
| `visionscan.tech` | `NS` | `launch1.spaceship.net`, `launch2.spaceship.net` | `899` | Unchanged from `MLR-0004` (`2026-12-27T18:36:25Z`). |
| `visionscan.tech` | `MX` | `1 smtp.google.com` | `1800` | Matches `remaining-backlog-evidence-baseline.json`. **Delta since `MLR-0004`:** on `2026-12-27`, `visionscan.tech` had no MX; Gmail/Google Workspace receiving is now live on the apex. |
| `visionscan.tech` | `TXT` | 1. `google-site-verification=wgeF_5KAyatyi9oTa3O62QH58BMdFCT_-rfyCkxjb_k`<br>2. `google-site-verification=UUGI6u4g3N_2qQeyYXPoKsO-bcHQ3d7hWStoBq4r910`<br>3. `v=spf1 include:_spf.google.com ~all` | `1800` | Search Console records match `MLR-0004`. **Delta since `MLR-0004`:** apex SPF `v=spf1 include:_spf.google.com ~all` is now published for Google Workspace (no `include:amazonses.com`, keeping apex Workspace mail separate from `mail.visionscan.tech`). |
| `_dmarc.visionscan.tech` | `TXT` | `DNS name does not exist` (`NXDOMAIN`) | — | Apex DMARC remains absent (`NXDOMAIN`), unchanged from `MLR-0004`. Separate from `_dmarc.mail.visionscan.tech`. |

---

## 3. Record-by-Record Approved Scope and Rollback Plan

This table reconciles the currently observed public DNS records against the approved baseline (`MAILER_LOCAL_EXTERNAL_BASELINE`, `MLR-0115`, `MLR-0120`) and defines the non-destructive rollback/preservation boundary for any future `MLR-0122` (`DNS_CHANGE`) review. **No DNS edits are performed or authorized by `MLR-0322`.**

| DNS Name & Type | Current Observed State (`2026-12-31T16:22:44Z`) | Approved Scope / Role | Preservation & Rollback Boundary (for future `MLR-0122`) |
|---|---|---|---|
| `bounce.mail.visionscan.tech` (`MX`) | `10 feedback-smtp.ap-south-1.amazonses.com` (`TTL 1799`) | Approved SES custom `MAIL FROM` MX in `ap-south-1` (`MLR-0120` `SUCCESS` with `REJECT_MESSAGE` on MX failure). | **Preserve.** Do not modify or remove without SES custom `MAIL FROM` reconfiguration; rollback target is restoring `10 feedback-smtp.ap-south-1.amazonses.com` (TTL `1800`). |
| `bounce.mail.visionscan.tech` (`TXT`) | `v=spf1 include:amazonses.com ~all` (`TTL 1800`) | Approved SES custom `MAIL FROM` SPF record (`MAILER_LOCAL_EXTERNAL_BASELINE`). | **Preserve.** Rollback target is restoring `v=spf1 include:amazonses.com ~all` (TTL `1800`). |
| `_dmarc.mail.visionscan.tech` (`TXT`) | `v=DMARC1; p=none` (`TTL 300`) | Owner-approved monitoring-only DMARC scope for `mail.visionscan.tech` (`MAILER_LOCAL_EXTERNAL_BASELINE`). | **Preserve for monitoring;** any future escalation (`rua`, `adkim`/`aspf`, `p=quarantine`/`p=reject`) requires explicit `MLR-0122` owner approval and rollback to `v=DMARC1; p=none` (`TTL 300`). |
| `<selector1..3>._domainkey.mail.visionscan.tech` (`CNAME`) | **Unknown** (selector tokens not in approved local evidence) | Required for SES Easy DKIM (`MLR-0120` reported `SUCCESS`, `RSA_2048_BIT`). | **Record tokens before any change.** Future `MLR-0122` diff must capture all 3 exact `<token>._domainkey.mail.visionscan.tech` names and `<token>.dkim.amazonses.com` targets from owner-supplied/AWS readback and preserve them verbatim. |
| `visionscan.tech` (`MX`) | `1 smtp.google.com` (`TTL 1800`) | **Distinct Gmail / Google Workspace receiving.** Out of scope for SES transactional sending. | **Do not touch.** Must never be overwritten by SES `feedback-smtp` MX. |
| `visionscan.tech` (`TXT`) | Two `google-site-verification=...` records + `v=spf1 include:_spf.google.com ~all` (`TTL 1800`) | **Distinct Google Search Console & Workspace SPF.** | **Do not touch.** Preserve Google verification and `_spf.google.com` intact; Mailer sends from `mail.visionscan.tech`, not apex `visionscan.tech`. |
| `_dmarc.visionscan.tech` (`TXT`) | `NXDOMAIN` | Apex DMARC is currently unconfigured (`MLR-0004` / `MLR-0322`). | **Out of scope here.** Any future apex DMARC change must account for live Google Workspace (`smtp.google.com`) and non-Mailer senders (`SenderIdentityRisks.md` §4.4). |

---

## 4. Missing Received-Header and Alignment Checklist

> **Critical boundary:** An existing public DNS record (`bounce.mail.visionscan.tech` MX/TXT, `_dmarc.mail.visionscan.tech`) or SES verification state (`VerifiedForSendingStatus=true`, DKIM `SUCCESS`, custom `MAIL FROM` `SUCCESS` in `MLR-0120`) **does NOT establish SPF, DKIM, or DMARC alignment for an actual received message.**

Before `MLR-0122` or any controlled live-send / pilot gate can claim end-to-end authentication alignment, the following received-header and runtime items remain **missing / open**:

1. **Exact SES Easy DKIM selector readback:** Capture the 3 `<token>._domainkey.mail.visionscan.tech` CNAME names and `*.dkim.amazonses.com` targets from `sesv2 get-email-identity` (or owner-supplied AWS console screenshot/export) and verify each via public DNS `Resolve-DnsName -DnsOnly`.
2. **Concrete `From` and `Reply-To` addresses:** Confirm the exact `From` address under `@mail.visionscan.tech` (e.g., `no-reply@mail.visionscan.tech` or `support@mail.visionscan.tech`) and `Reply-To` address (`support@visionscan.tech` vs. subdomain) pinned in `Mailer:Ses:FromEmailAddress` (`SesSetupPlan.md`).
3. **Controlled-send `Authentication-Results` header inspection (at an authorized mailbox, e.g., Gmail):**
   - [ ] **`Return-Path` / RFC 5321 `Mail From`:** Verify the received message envelope uses `<local>@bounce.mail.visionscan.tech` (organizational/subdomain match to `From: ...@mail.visionscan.tech`) and `spf=pass`.
   - [ ] **DKIM signature (`DKIM-Signature`):** Verify `d=mail.visionscan.tech` (exact match to RFC 5322 `From` domain), `s=<verified-ses-selector>`, and `dkim=pass`.
   - [ ] **DMARC evaluation:** Verify `dmarc=pass` (`p=NONE`) with `header.from=mail.visionscan.tech` and relaxed alignment (`aspf=r`, `adkim=r`) confirmed for both SPF and DKIM.
4. **DMARC reporting (`rua`) decision:** Confirm whether `_dmarc.mail.visionscan.tech` requires a `rua=` reporting mailbox and whether/when policy enforcement moves beyond `p=none` (requires separate `DNS_CHANGE` approval in `MLR-0122`).
5. **SES event destination & feedback loop (`MLR-0121` / `MLR-0321`):** Verify `visionscan-transactional` event destinations and Mailer feedback worker consumption (separate from DNS preflight; `MLR-0115` noted `Monitoring not set up` and zero event destinations).

---

## 5. Checks Executed and Open Acceptance Items

### 5.1 Checks Executed (This Story)

- **Public DNS readback (`2026-12-31T16:22:44Z`):** `Resolve-DnsName -DnsOnly` for `bounce.mail.visionscan.tech` (`MX`, `TXT`), `_dmarc.mail.visionscan.tech` (`TXT`), `_dmarc.visionscan.tech` (`TXT`), `mail.visionscan.tech` (`MX`, `TXT`), and `visionscan.tech` (`MX`, `TXT`, `NS`) — exit `0`, zero lookup failures.
- **Input & receipt verification:** `Get-FileHash -Algorithm SHA256` on all 6 cited governance/evidence files; native `mailer_external.py show --compact` verification of `MLR-0005` (`Done`), `MLR-0115` (`Done`), `MLR-0120` (`Done`), and `MLR-0122` (`To Do`).
- **Workspace hygiene & secret scan:** `git diff --check` and `gitleaks protect --staged --redact --no-banner` (run at commit/submission).

### 5.2 Open Acceptance Items (Explicitly Out of Scope for `MLR-0322`)

- `MLR-0122` (`DNS_CHANGE` gate, depends on `MLR-0005` and `MLR-0121`) remains `To Do` and requires explicit domain-owner approval for any DNS diff (`DnsApprovedDiff.md`).
- SES DKIM selector names for `mail.visionscan.tech` remain **Unknown** locally until supplied by an authorized AWS readback or owner record.
- Received-header SPF/DKIM/DMARC alignment proof remains **Open** until a separately authorized controlled send is inspected.
- No AWS/SES API calls, no DNS writes, no live email sends, and no `.NET` code changes were performed.
