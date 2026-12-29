# Mailer Message Data Classification and Retention

**Story:** `MLR-0008` — Classify message data and retention (Parent V3: `00.04`, unit 1/2, Wave `W0`, Role `A04`).
**Status:** Local discovery artifact for independent matching-commit review. Grants no live provider, app, recipient, backup-expiry, or production approval.

## 1. Decision Provenance and Scope

This classification records the owner-approved local retention decision from [local-retention-canary-20261227.md](../../governance/decisions/local-retention-canary-20261227.md) (recorded at `2026-12-27T16:41:42.022114+00:00`, commit `7c954293dcff8d6b465598a79cc86060afa240f4`, approved draft SHA256 `3bf8cc45af6f380c26e8c2ebceb8c2fd24f888a149c0662f71b11f7a0d3fd10d`):

- **Owner approval:** “Approve both decisions as drafted for local-only work”
- **Authorized gates:** `DISCOVERY_OWNER`, `LOCAL_DISCOVERY_MLR_0008_20261227`
- **Hard dependency:** `MLR-0003` ([AppOwnerConfirmations.md](AppOwnerConfirmations.md), independently `Done` at revision `99031692c7e73438b4fc99e83fb9f15a933803f3`)
- **Invariants:** [CORE_CONTRACT.md](../../docs/CORE_CONTRACT.md) — no raw email content in this artifact, operational logs, or deletion audits; synthetic `.invalid` fixtures only for local work; no live email, AWS, DNS, or production changes.

## 2. Data Classes and Retention Policy (Decision A — MLR-0008)

| Category | Data Class | Classification & Handling | Retention / Expiry Rule |
| --- | --- | --- | --- |
| Message content | Rendered bodies, subjects, template variables, and any other stored rendered content | **Restricted content.** Keep content out of operational logs, deletion audits, and this artifact. | Expire only the encrypted rendered payload **7 days after the later of render time and proven settled-terminal time for the last recipient**. Require explicit configured TTL, trustworthy UTC timestamps, and settled status for every recipient. Missing or inconsistent evidence, holds, active leases, retryable, pending, or `Unknown` outcomes keep the payload ineligible. |
| Message & event facts | Message and delivery facts (scoped identifiers, status, route version, event category, and timestamps needed for reconciliation) and deletion-audit facts | **Scoped operational & audit metadata.** No raw email content. | Propose **90 days** for routine review of normalized telemetry and deletion-audit facts, with any longer incident hold recorded and reviewed. This batch preserves these facts and adds no event or audit purge. |
| Message intake & correlation | Idempotency and replay evidence (intake keys, canonical request hashes, attempt and callback correlation, dedupe, and reconciliation facts) | **Scoped correlation metadata.** | Preserve the existing **24-hour intake key window**. Preserve attempt and callback correlation, dedupe, and reconciliation facts across the approved retry and callback windows. Payload cleanup cannot shorten those windows or delete evidence for an unresolved attempt. |
| Suppression & consent | Suppression and consent evidence (minimum necessary scoped recipient matching value or existing protected address representation, scope, reason, provenance, and timestamps) | **Protected compliance evidence.** Keep suppression matching information out of inventory and audit outputs where unauthorized. | Review necessity every **90 days**. Active suppression and withdrawal evidence have **no automatic expiry** in this batch. Complaint and global enforcement remain intact. |
| Credentials & backups | Credentials, tokens, reset links, and backups | **Restricted secrets / infrastructure boundary.** Keep tokens, secrets, and reset links out of the classification artifact, logs, audits, and fixtures. | Preserve verified backup and restore boundaries. Any live backup or data-expiry schedule requires a separate owner decision. |

## 3. Ownership and Pending Privacy / Legal Review Tasks

- **Accountable retention decision owner:** **Saransh Dwivedi** (owns the Mailer retention decision and coordinates privacy and legal review; record a different accountable name if applicable).
- **Privacy and legal review status:** **Pending.** Approval of the local-only draft does **not** assert that privacy or legal reviews have already occurred.

The following human review tasks remain **Pending** before any live use:

1. **Privacy & legal confirmation of data classes** (owner: Saransh Dwivedi coordinating Privacy/Legal — *Pending*).
2. **Confirmation of approved use** across the owner-confirmed planning categories from `MLR-0003` (owner: Saransh Dwivedi coordinating Privacy/Legal — *Pending*).
3. **Confirmation of deletion and hold exceptions** (owner: Saransh Dwivedi coordinating Privacy/Legal — *Pending*).
4. **Confirmation of backup expiry** and live backup/data-expiry schedules (owner: Saransh Dwivedi coordinating Privacy/Legal — *Pending*).
5. **Confirmation of minimum suppression evidence** required before live use (owner: Saransh Dwivedi coordinating Privacy/Legal — *Pending*).

## 4. Local Code Alignment and Follow-Up Boundaries

- **Pure selection logic (`MLR-0255`):** [RetentionPolicy.cs](../../../../../services/mailer/src/Mailer.Application/Privacy/RetentionPolicy.cs) (`43f334d`) implements `RetentionPolicy.Evaluate` for `RetentionArtifactKind.RenderedContent`, `SuppressionFact`, and `AuditFact`, failing closed when policy/TTL is missing or invalid, when records are held or in-flight/unsettled/`Unknown`, when timestamps are missing/contradictory/future, or when the artifact kind is `SuppressionFact` or `AuditFact` (which are always preserved).
- **Scoped follow-up implementation (`MLR-0133`, `MLR-0134`):** `MLR-0133` builds on `MLR-0255` selection logic, and `MLR-0134` applies only the exact test migration and audited expiry behavior in the isolated fixture—revalidating scope, holds, state, and cutoff at deletion time, deleting only eligible rendered payload in one transaction, and recording a redacted audit (opaque identifier, scope, action, reason, and UTC time). Host job scheduling and production deletes remain outside those stories.
- **Unresolved / separate gates:** Live provider activation, app integration (`MLR-0139`–`MLR-0145`), security-mail (`MLR-0186`–`MLR-0187`), canary safety (`MLR-0009`), live recipient cohorts, and production backup/data-expiry schedules remain gated and unapproved.
