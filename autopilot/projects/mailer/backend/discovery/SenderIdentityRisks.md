# Sender Identities and Alignment Risks (MLR-0005)

- **Story:** `MLR-0005` · Identify sender identities and alignment risks
- **Gate:** `LOCAL_DOMAIN_DISCOVERY_MLR_0004_0005`
- **Baseline Inventory:** Builds on the independently accepted [DomainInventory.md](./DomainInventory.md) (`MLR-0004`, public DNS observed `2026-12-27T18:36:25Z` for base domains and `2026-12-27T18:36:40Z` for documented sending subdomains; zero lookup failures).
- **Owner & Scope Boundary:** `Saransh Dwivedi/team` ([domain-dns-and-aws-direction-20261227.md](../../governance/decisions/domain-dns-and-aws-direction-20261227.md)). Discovery only: no DNS changes, no AWS/SES console or API queries, no simulated verified identities, no live email sends, and no configuration publishing recommendations.

---

## 1. Sources Inspected (Verified Local & Read-Only Observations)

1. `autopilot/projects/mailer/backend/discovery/DomainInventory.md` (independently accepted `MLR-0004` public DNS inventory)
2. `autopilot/projects/mailer/governance/decisions/domain-dns-and-aws-direction-20261227.md` (owner confirmation of the four portfolio base domains, AWS/SES v2 direction, and read-only scope)
3. `C:/Projects/Coefficiant/docs/ops/server-handover.md` (SHA-256 `06b715e65b5986526a9e2545fa64f97434877c21fc2c27805456d39d03fc6565`)
4. `C:/Projects/Coefficiant/docs/architecture/sending-domain-strategy.md` (SHA-256 `4c41e8bae21985cd9e571b5c535d8a6527f139133fe55438ba9343f8388d100a`)
5. `C:/Projects/Coefficiant/docs/architecture/email-authentication-dns-checklist.md` (SHA-256 `2d85aa7775d44cfdd9417cf448828a0bb0de30a64996ca60829c4918d40d38e1`)
6. `autopilot/projects/mailer/backend/operations/SesSetupPlan.md` (existing offline SES v2 configuration and DNS contract)

---

## 2. Per-Brand Sender Identity, Planning Examples, and Deployed DNS Evidence

Every item below explicitly separates **planning examples** (from architecture/handover docs), **deployed public DNS evidence** (from `DomainInventory.md`), and **unknowns** (where no approved source supplies a sender address, subdomain, or DKIM selector).

### 2.1 Portfolio Summary Matrix

| Brand / Base Domain | Documented `From` Domain / Address (Source Type) | Documented `Reply-To` Domain / Address (Source Type) | Deployed SPF (`TXT`) | Deployed DMARC (`_dmarc.<domain>`) | DKIM Selector & Deployed Record | SES Identity Status (Separate from DNS) |
|---|---|---|---|---|---|---|
| **Coefficiant**<br>`coefficiant.com` | **Planning examples:**<br>• Security/Auth: `security@auth.coefficiant.com`, `support@mail.coefficiant.com`<br>• Billing/System: `billing.<app-domain>`, `mail.<app-domain>` (no concrete address)<br>• Marketing/Growth: `news@updates.coefficiant.com`, `hello@news.coefficiant.com`<br>**Operational (non-Mailer):**<br>• Host notifier / CI-CD use Gmail SMTP alias (`PIPELINE_EMAIL_FROM` / `-FromAddress`; exact value **unknown**)<br>• Maintenance 503 page displays `hello@coefficiant.com` | **Planning examples:**<br>• Security/Transactional: `support@coefficiant.com`<br>• Marketing: `feedback@coefficiant.com`, `no-reply@updates.coefficiant.com` | **Apex `coefficiant.com`:** No SPF record (`No record`)<br>**Subdomains (`mail.`, `auth.`, `updates.`, `news.`):** No record (`NXDOMAIN`) | **Apex `_dmarc.coefficiant.com`:** `v=DMARC1; p=none;` (TTL 1800; monitoring-only, no `rua`/`ruf`)<br>**Subdomains (`_dmarc.<sub\>`):** No record (`NXDOMAIN`) | **Example selector only:** `s1` on `mail.coefficiant.com` (`s1._domainkey.mail.coefficiant.com` → **No record / NXDOMAIN**)<br>**Apex & other subdomains:** **Unknown** (no selector supplied by an approved source) | **Unverified / Unknown** (not queried in AWS SES; DNS records do not establish SES verification) |
| **GenZ.blog**<br>`genz.blog` | **Planning example:**<br>• `mail.genz.blog` (domain only in `email-authentication-dns-checklist.md`; concrete `From` address **unknown**)<br>• Generic pattern: `notifications.<baseDomain>` | **Unknown** (no `Reply-To` address or domain documented in approved sources) | **Apex `genz.blog`:** `v=spf1 include:_spf.google.com ~all` (TTL 1800; authorizes Google only, no SES include)<br>**Subdomain `mail.genz.blog`:** No record (`NXDOMAIN`) | **Apex `_dmarc.genz.blog`:** No record (`NXDOMAIN`)<br>**Subdomain `_dmarc.mail.genz.blog`:** No record (`NXDOMAIN`) | **Unknown** (no DKIM selector supplied for `genz.blog` or `mail.genz.blog` by an approved source) | **Unverified / Unknown** (not queried in AWS SES) |
| **VisionScan**<br>`visionscan.tech` | **Unknown** (no concrete `From` address or sending subdomain documented; only generic patterns `auth.`, `mail.`, `billing.`, `notifications.`, `news.`, `updates.` exist in strategy/checklist docs) | **Unknown** (no `Reply-To` address or domain documented in approved sources) | **Apex `visionscan.tech`:** No SPF record (`No record`) | **Apex `_dmarc.visionscan.tech`:** No record (`NXDOMAIN`) | **Unknown** (no DKIM selector supplied by an approved source) | **Unverified / Unknown** (not queried in AWS SES) |
| **Scapier**<br>`scapier.com` | **Unknown** (no concrete `From` address or sending subdomain documented; only generic patterns exist in strategy/checklist docs) | **Unknown** (`server-handover.md` mentions a frontend support `mailto` contact link without naming the address) | **Apex `scapier.com`:** No SPF record (`No record`) | **Apex `_dmarc.scapier.com`:** No record (`NXDOMAIN`) | **Unknown** (no DKIM selector supplied by an approved source) | **Unverified / Unknown** (not queried in AWS SES) |

---

## 3. Separation of Public Policy Conclusions vs. SES Identity Verification

1. **Public DNS conclusions are strictly limited to observed DNS state:**
   - **Deployed public mail authentication is absent or incomplete on all four brands:**
     - `coefficiant.com` publishes `v=DMARC1; p=none;` without `rua`/`ruf` reporting and has **no SPF** record.
     - `genz.blog` publishes Google-only SPF (`v=spf1 include:_spf.google.com ~all`) and has **no DMARC** record.
     - `visionscan.tech` and `scapier.com` publish **no MX, no SPF, and no DMARC** records.
     - None of the five documented concrete sending subdomains (`mail.coefficiant.com`, `auth.coefficiant.com`, `updates.coefficiant.com`, `news.coefficiant.com`, `mail.genz.blog`) or the example selector (`s1._domainkey.mail.coefficiant.com`) exist in public DNS (`NXDOMAIN`).
   - **Non-mail TXT records are not mail policy:** All four apex domains publish two `google-site-verification=...` TXT records for Google Search Console ownership (`server-handover.md`), which provide no SPF, DKIM, DMARC, or SES authorization.
2. **SES identity verification is completely separate and remains Unverified / Unknown:**
   - Public DNS presence (such as `coefficiant.com` DMARC `p=none;` or `genz.blog` SPF) does **not** verify an identity in Amazon SES v2, does **not** prove custom `MAIL FROM` configuration, and does **not** establish SES DKIM signing or alignment.
   - Public DNS absence proves no public SES/SPF/DMARC policy is currently live for those subdomains, but it does **not** determine whether any AWS account, SES region, pending/verified SES identity, or configuration set exists in AWS.
   - Per `SesSetupPlan.md`, `Mailer.Worker` (`TransportRegistration.cs`) and `Mailer.Transport.Ses` (`SesRequestMapper.cs`) fail closed unless a pinned, enabled, `Verified` route version (`ses-v2`), matching `InstanceId`, region, workload identity, bare `Mailer:Ses:FromEmailAddress`, and `ConfigurationSetName` are present. Those runtime/AWS facts are outside this discovery scope.

---

## 4. Alignment and Drift Risks Identified

1. **Missing or Non-Enforcing Public Authentication (Spoofing & Deliverability Risk):**
   - `coefficiant.com` has `p=none` with no `rua` aggregate reporting and no apex SPF record, giving zero enforcement and zero DMARC failure visibility.
   - `genz.blog` has no DMARC record (`NXDOMAIN`) and an apex SPF record limited to `_spf.google.com`; any non-Google sender using `@genz.blog` would fail SPF with no DMARC policy governing handling.
   - `visionscan.tech` and `scapier.com` have no SPF, no DMARC, and no MX records, leaving both domains unauthenticated for any outbound mail and unmonitored for spoofing.
2. **Non-Existent Planned Sending Subdomains vs. Architecture Mandate:**
   - `sending-domain-strategy.md` mandates strict isolation between transactional (`auth.*` / `mail.*` / `billing.*` targeting `p=reject`) and marketing (`news.*` / `updates.*` targeting `p=quarantine` or `p=reject`) streams, and forbids using the apex domain as `Return-Path` for bulk campaigns.
   - Currently, **zero** sending subdomains exist in public DNS (`NXDOMAIN`), and `visionscan.tech` and `scapier.com` lack any documented concrete sending subdomains or `From`/`Reply-To` addresses.
3. **Subdomain Naming Drift Across Approved Architecture Documents:**
   - `sending-domain-strategy.md` specifies `auth.<app-domain>`, `mail.<app-domain>`, `billing.<app-domain>`, `news.<app-domain>`, and `updates.<app-domain>`.
   - `email-authentication-dns-checklist.md` specifies `mail.<baseDomain>` (Security / Auth), `notifications.<baseDomain>` (Transactional, yet gives `mail.genz.blog` as the example), and `news.<baseDomain>` (Marketing / Bulk).
   - Without a single canonical mapping per brand and stream, DNS records, SES identities, and `Mailer:Ses:FromEmailAddress` route pins risk diverging.
4. **Legacy / Operational Sender Drift vs. Amazon SES v2 Target:**
   - `server-handover.md` documents active Google Workspace MX (`smtp.google.com` on `coefficiant.com` and `genz.blog`), Windows host monitor mail via Gmail SMTP (`-FromAddress` alias), CI/CD notifications via `PIPELINE_EMAIL_FROM` / Gmail SMTP, and a legacy SendGrid monitor probe (currently HTTP 401). `email-authentication-dns-checklist.md` also still lists `include:sendgrid.net` as an example.
   - **Risk:** Enforcing strict DMARC (`p=reject`) on an apex domain (`coefficiant.com` or `genz.blog`) or changing apex SPF without inventorying and aligning existing Google Workspace / operational alert senders could cause legitimate operational or Workspace mail to fail authentication or be rejected.
5. **`From` vs. `Reply-To` and Strict Alignment (`adkim=s` / `aspf=s`) Risk:**
   - `sending-domain-strategy.md` pairs subdomain `From` addresses (e.g., `security@auth.coefficiant.com`, `news@updates.coefficiant.com`) with apex `Reply-To` addresses (`support@coefficiant.com`, `feedback@coefficiant.com`).
   - While `Reply-To` does not break RFC 7489 DMARC alignment, DMARC pass requires aligned RFC 5321 `Mail From` (SPF) and/or DKIM `d=` matching the RFC 5322 `From` domain (`auth.coefficiant.com`, `mail.coefficiant.com`, `updates.coefficiant.com`, etc.). Under SES v2, default `MAIL FROM` uses an Amazon SES domain (failing SPF alignment unless a custom `MAIL FROM` subdomain under the `From` domain is configured), making aligned DKIM (`d=<sending-subdomain>`) mandatory for DMARC pass—and strict alignment (`adkim=s` / `aspf=s`) will fail if `d=` or custom `MAIL FROM` is verified only at a different subdomain or apex without exact match.
6. **DKIM Selector & Key-Management Unknowns:**
   - Approved sources provide only one example selector (`s1._domainkey.mail.coefficiant.com`, currently `NXDOMAIN`), which follows a manual `TXT` key pattern rather than SES Easy DKIM (3 provider-issued `CNAME` selectors per verified identity). No actual DKIM selectors are known for any of the four brands.
7. **Route-Pinning Coupling in Mailer (`SesSetupPlan.md`):**
   - `SesSetupPlan.md` enforces one bare `Mailer:Ses:FromEmailAddress` and one `ConfigurationSetName` per pinned `InstanceId` route version, with transactional-only scope for the current adapter. Any drift between the documented brand `From` identity and the route's verified SES identity will fail closed before `SendEmail` is constructed.

---

## 5. Evidence Needed for a Future Rollout (Out of Scope Here)

Before any DNS publication, SES identity verification, or live send is authorized in a later phase, a future rollout needs:

1. **Canonical Per-Brand Identity & Stream Table (Owner-Confirmed):**
   - Exact `From` address, `Reply-To` address, and sending subdomain per brand (`coefficiant.com`, `genz.blog`, `visionscan.tech`, `scapier.com`) and stream, resolving the `auth.` / `mail.` / `billing.` / `notifications.` / `news.` / `updates.` naming discrepancy.
2. **Inventory of Non-Mailer Operational Senders:**
   - Confirmation of all active Google Workspace, host-monitor, and CI/CD `From` addresses/providers on `coefficiant.com` and `genz.blog` so apex DMARC/SPF decisions do not break existing operational mail.
3. **AWS Account, Region, and SES Identity Evidence (`MLR-0006` / `MLR-0007` & `SesSetupPlan.md`):**
   - Confirmed `<ACCOUNT_ID>`, `<REGION>`, `<WORKLOAD_IDENTITY>`, `<CONFIGURATION_SET>`, and `<TRANSPORT_INSTANCE_ID>`.
   - SES-issued DKIM selector names/CNAMEs and custom `MAIL FROM` subdomain selections for each verified identity.
   - SES production access / sandbox exit, sending quota, and approved recipient cohort evidence.
4. **Separate DNS-Owner Change Record & Live Verification:**
   - Explicit DNS-owner approval and change record for any future SPF, DKIM, DMARC (`rua`/`ruf` monitored mailbox), and custom `MAIL FROM` records, followed by post-change public DNS and SES verification checks.

---

## 6. Verification and Limitations

- **Source & Read-Only Checks:** All facts in this document come directly from `DomainInventory.md` (`MLR-0004` read-only `Resolve-DnsName -DnsOnly` observations at `2026-12-27T18:36:25Z` and `2026-12-27T18:36:40Z`, zero lookup failures) and the six local source documents listed in Section 1.
- **Limitations:**
  - Unavailable sender addresses (`genz.blog` concrete `From`/`Reply-To`, `visionscan.tech` and `scapier.com` `From`/`Reply-To`, operational CI/CD/monitor addresses) and unavailable DKIM selectors are marked **Unknown**.
  - AWS SES identity verification, custom `MAIL FROM`, configuration sets, and account/region/quota state were not queried and remain **Unverified / Unknown**.
  - No DNS changes, no SES API/console calls, no simulated verified identities, no live email sends, and no `.NET` code changes were performed.
