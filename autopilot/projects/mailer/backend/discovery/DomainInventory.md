# Domain and DNS Inventory (MLR-0004)

- **Story:** `MLR-0004` · Record domain and DNS ownership
- **Gate:** `LOCAL_DOMAIN_DISCOVERY_MLR_0004_0005`
- **Owner & DNS Control:** `Saransh Dwivedi/team` (owner-confirmed in [domain-dns-and-aws-direction-20261227.md](../../governance/decisions/domain-dns-and-aws-direction-20261227.md), recorded `2026-12-27T18:25:31.334632+00:00`)
- **Confirmed Cloud / Mail Direction:** AWS services; Amazon SES v2 (`ses-v2`) is the email transport named in the Mailer plan ([SesSetupPlan.md](../operations/SesSetupPlan.md))
- **Observation Method:** Read-only public DNS queries (`Resolve-DnsName -DnsOnly` against public DNS) and inspection of existing local source documents. No DNS writes, AWS API/console calls, SES identity queries, or live email sends were performed.

## 1. Existing Sources Inspected

1. `autopilot/projects/mailer/governance/decisions/domain-dns-and-aws-direction-20261227.md` (owner confirmation of domain ownership, DNS control by `Saransh Dwivedi/team`, AWS direction, and read-only scope)
2. `C:/Projects/Coefficiant/docs/ops/server-handover.md` (SHA-256 `06b715e65b5986526a9e2545fa64f97434877c21fc2c27805456d39d03fc6565`)
3. `C:/Projects/Coefficiant/docs/architecture/sending-domain-strategy.md` (SHA-256 `4c41e8bae21985cd9e571b5c535d8a6527f139133fe55438ba9343f8388d100a`)
4. `C:/Projects/Coefficiant/docs/architecture/email-authentication-dns-checklist.md` (SHA-256 `2d85aa7775d44cfdd9417cf448828a0bb0de30a64996ca60829c4918d40d38e1`)
5. `autopilot/projects/mailer/backend/operations/SesSetupPlan.md` (existing SES v2 offline configuration and DNS plan)

## 2. Portfolio Base Domains (Owner-Confirmed)

All four documented portfolio base domains are owned by **Saransh Dwivedi/team** with owner-confirmed DNS control. Public DNS records below were observed at **`2026-12-27T18:36:25Z`**. All queries completed without lookup failures.

| Brand / Portfolio App | Base Domain | Owner / DNS Control | Observation Time (UTC) | NS | MX | Mail-Related TXT (SPF / Verification) | DMARC (`_dmarc.<domain>`) | SES Identity Status |
|---|---|---|---|---|---|---|---|---|
| **Coefficiant** | `coefficiant.com` | Saransh Dwivedi/team | `2026-12-27T18:36:25Z` | `launch1.spaceship.net`, `launch2.spaceship.net` (TTL 1800) | `1 smtp.google.com` (TTL 60) | **No SPF record** (`No record`). Two `google-site-verification=...` TXT records present (TTL 60). | `v=DMARC1; p=none;` (TTL 1800). Monitoring-only policy (`p=none`); no `rua`/`ruf` reporting address. | **Unverified** (not queried in AWS SES; DNS presence does not establish SES verification). |
| **GenZ.blog** | `genz.blog` | Saransh Dwivedi/team | `2026-12-27T18:36:25Z` | `launch1.spaceship.net`, `launch2.spaceship.net` (TTL 1800) | `1 smtp.google.com` (TTL 1800) | `v=spf1 include:_spf.google.com ~all` (TTL 1800); two `google-site-verification=...` TXT records (TTL 1800). Authorizes Google only; no SES include. | **No record** (`_dmarc.genz.blog`: NXDOMAIN / DNS name does not exist). | **Unverified** (not queried in AWS SES; DNS presence does not establish SES verification). |
| **VisionScan** | `visionscan.tech` | Saransh Dwivedi/team | `2026-12-27T18:36:25Z` | `launch1.spaceship.net`, `launch2.spaceship.net` (TTL 1800) | **No record** (SOA returned; no MX published). | **No SPF record** (`No record`). Two `google-site-verification=...` TXT records present (TTL 1800). | **No record** (`_dmarc.visionscan.tech`: NXDOMAIN / DNS name does not exist). | **Unverified** (not queried in AWS SES). |
| **Scapier** | `scapier.com` | Saransh Dwivedi/team | `2026-12-27T18:36:25Z` | `launch1.spaceship.net`, `launch2.spaceship.net` (TTL 1800) | **No record** (SOA returned; no MX published). | **No SPF record** (`No record`). Two `google-site-verification=...` TXT records present (TTL 60). | **No record** (`_dmarc.scapier.com`: NXDOMAIN / DNS name does not exist). | **Unverified** (not queried in AWS SES). |

### Base Domain Observation Notes

- **Authoritative DNS Provider:** All four base domains delegate to `launch1.spaceship.net` and `launch2.spaceship.net` (Spaceship DNS).
- **Non-mail TXT records observed:** Each base domain currently publishes two `google-site-verification=...` TXT records (consistent with Search Console Domain property verification noted in `server-handover.md`). Search Console DNS verification is not SES identity verification or Mailer authorization.
- **No lookup failures:** Every base-domain query resolved cleanly against public DNS. Absence of `MX`, `SPF`, or `_dmarc` records above represents **No record** (empty RRset / SOA-only or NXDOMAIN), not a resolver failure.

## 3. Source-Identified Sending Subdomains (Documented Hostnames)

`sending-domain-strategy.md` and `email-authentication-dns-checklist.md` document concrete sending-subdomain hostnames for `coefficiant.com` and `genz.blog` (plus generic pattern templates `auth.<app-domain>`, `mail.<app-domain>`, `billing.<app-domain>`, `notifications.<baseDomain>`, `news.<app-domain>`, `updates.<app-domain>`). No concrete sending-subdomain hostnames are documented in those sources for `visionscan.tech` or `scapier.com`.

Public DNS queries for all documented concrete sending-subdomain hostnames and the documented DKIM selector example were observed at **`2026-12-27T18:36:40Z`**:

| Documented Hostname | Source Document | Observation Time (UTC) | NS | MX | TXT (SPF / DKIM) | DMARC (`_dmarc.<host>`) | Status |
|---|---|---|---|---|---|---|---|
| `mail.coefficiant.com` | `sending-domain-strategy.md`, `email-authentication-dns-checklist.md` | `2026-12-27T18:36:40Z` | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record / Unverified** |
| `auth.coefficiant.com` | `sending-domain-strategy.md` | `2026-12-27T18:36:40Z` | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record / Unverified** |
| `updates.coefficiant.com` | `sending-domain-strategy.md` | `2026-12-27T18:36:40Z` | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record / Unverified** |
| `news.coefficiant.com` | `sending-domain-strategy.md`, `email-authentication-dns-checklist.md` | `2026-12-27T18:36:40Z` | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record / Unverified** |
| `mail.genz.blog` | `email-authentication-dns-checklist.md` | `2026-12-27T18:36:40Z` | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record** (NXDOMAIN) | **No record / Unverified** |
| `s1._domainkey.mail.coefficiant.com` | `email-authentication-dns-checklist.md` (DKIM example) | `2026-12-27T18:36:40Z` | — | — | **No record** (NXDOMAIN) | — | **No record / Unverified** |

## 4. Status Definitions and Boundaries

- **No record:** The DNS query succeeded and the authoritative/recursive resolver returned either `DNS name does not exist` (NXDOMAIN) or an SOA-only / empty answer for the requested record type.
- **Lookup failure:** A resolver timeout, `SERVFAIL`, or network error preventing determination. **Zero lookup failures** occurred in this observation pass.
- **Unverified:** State that cannot be established from public DNS queries alone—including AWS SES domain/address verification status, custom `MAIL FROM` configuration, DKIM selector key validity/ownership in SES, DMARC alignment in live mail, and AWS account/region/quota status.
- **Website hostnames are not sender subdomains:** `server-handover.md` lists operational website/service hostnames (`admin.coefficiant.com`, `blog.coefficiant.com`, `logs.coefficiant.com`, `ops.coefficiant.com`, `seo.scapier.com`, and `alighte.com`). None of these are claimed or treated as a configured `MAIL FROM` or SES sender subdomain.

## 5. Material Discrepancies in Source Names and Records

1. **Subdomain naming inconsistency across architecture docs:** `sending-domain-strategy.md` defines `auth.<app-domain>` / `mail.<app-domain>` (Security & Auth), `billing.<app-domain>` / `mail.<app-domain>` (Billing & System), and `news.<app-domain>` / `updates.<app-domain>` (Marketing & Growth), whereas `email-authentication-dns-checklist.md` maps `Transactional` to pattern `notifications.<baseDomain>` while giving `mail.genz.blog` as the example. None of these sending subdomains exist in public DNS yet.
2. **Legacy/operational mail providers vs. Mailer SES v2 target:** `server-handover.md` records Google Workspace (`smtp.google.com` MX on `coefficiant.com` and `genz.blog`), Gmail SMTP for Windows host monitor alerts, and SendGrid (HTTP 401 on monitor mail test), and `email-authentication-dns-checklist.md` includes `include:sendgrid.net` and `include:_spf.google.com` examples. By contrast, `domain-dns-and-aws-direction-20261227.md` and `SesSetupPlan.md` specify **Amazon SES v2** on AWS as the Mailer transport.
3. **Portfolio boundary vs. handover estate:** `server-handover.md` includes `alighte.com` alongside `coefficiant.com`, `genz.blog`, `visionscan.tech`, and `scapier.com`. Per `domain-dns-and-aws-direction-20261227.md`, only the four named base domains (`coefficiant.com`, `genz.blog`, `visionscan.tech`, `scapier.com`) are in this Mailer portfolio inventory.
4. **Placeholder vs. published authentication:** `coefficiant.com` publishes `v=DMARC1; p=none;` without `rua`, `genz.blog` publishes Google-only SPF (`~all`) without DMARC, and `visionscan.tech` / `scapier.com` publish neither MX, SPF, nor DMARC.

## 6. Open Rollout Prerequisites (Out of Scope for MLR-0004)

- **MLR-0005:** Sender identity and alignment risk assessment (`autopilot/projects/mailer/backend/discovery/SenderIdentityRisks.md`), following independent review of `MLR-0004`.
- **MLR-0006 / MLR-0007:** SES region comparison and Mumbai/region decision evidence requirements.
- **AWS / SES prerequisites (not executed):** AWS account ID confirmation, SES v2 identity verification, DKIM CNAME/TXT publication, custom `MAIL FROM` subdomain & SPF/MX setup, DMARC policy & `rua` reporting mailbox setup, configuration sets, production access / sandbox exit, sending quota, and approved recipient cohort.
