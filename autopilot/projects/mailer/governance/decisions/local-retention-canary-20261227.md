# Mailer owner decision for local retention and canary

- Owner approval: “Approve both decisions as drafted for local-only work”
- Source: Owner answered the retention-and-canary approval question in this conversation.
- Recorded at: 2026-12-27T16:41:42.022114+00:00
- Approved draft SHA256: 3bf8cc45af6f380c26e8c2ebceb8c2fd24f888a149c0662f71b11f7a0d3fd10d
- Exact scope: MLR-0008, MLR-0009, MLR-0133 and MLR-0134. Use the existing Gemini scheduler and independent reviews.

## Decision A — MLR-0008 retention

| Data class | Proposed handling |
| --- | --- |
| Rendered bodies, subjects, template variables and any other stored rendered content | Treat as restricted content. Expire only the encrypted rendered payload **7 days after the later of render time and proven settled-terminal time for the last recipient**. Require explicit configured TTL, trustworthy UTC timestamps and settled status for every recipient. Missing or inconsistent evidence, holds, active leases, retryable, pending or Unknown outcomes keep the payload ineligible. Keep content out of operational logs and deletion audits. |
| Message and delivery facts | Keep only scoped identifiers, status, route version, event category and timestamps needed for reconciliation. Propose **90 days** for routine review of normalized telemetry and deletion-audit facts, with any longer incident hold recorded and reviewed. This batch preserves these facts and adds no event or audit purge. |
| Idempotency and replay evidence | Preserve the existing **24-hour intake key window**. Preserve attempt and callback correlation, dedupe and reconciliation facts across the approved retry and callback windows. Payload cleanup cannot shorten those windows or delete evidence for an unresolved attempt. |
| Suppression and consent evidence | Preserve the minimum necessary scoped recipient matching value or existing protected address representation, scope, reason, provenance and timestamps. Review necessity every **90 days**. Active suppression and withdrawal evidence have no automatic expiry in this batch. Complaint and global enforcement remain intact. Keep suppression matching information out of inventory and audit outputs where it is unauthorized. |
| Credentials and backups | Keep tokens, secrets and reset links out of the classification artifact, logs, audits and fixtures. Preserve verified backup and restore boundaries. Any live backup or data-expiry schedule requires a separate decision. |

**Ownership to confirm.** Saransh Dwivedi owns the Mailer retention decision and coordinates privacy and legal review. Record a different accountable name if applicable. The privacy and legal review tasks are to confirm data classes, approved use, deletion and hold exceptions, backup expiry and the minimum suppression evidence before live use. Approval of this draft does not assert that those reviews have already occurred.

**Implementation after approval.** MLR-0133 builds on the already accepted MLR-0255 selection logic. MLR-0134 applies only the exact test migration and audited expiry behavior in the isolated fixture. Revalidate scope, holds, state and cutoff at deletion time. In one transaction, delete only eligible rendered payload and record a redacted audit with the opaque identifier, scope, action, reason and UTC time. Check retries, atomic rollback and preserved suppression/audit evidence. Host job scheduling and production deletes are outside these exact story files.

## Decision B — MLR-0009 canary stop and rollback

**Scope and recipient policy to approve.** Rehearse one synthetic, non-security transactional route on one test tenant and stream, using one pinned route version, an immutable template, fake transport and an allowlist of up to three synthetic .invalid slots. Cap at **10 messages per run, 1 message per slot per scenario, 1 message/second and 15-minute message expiry**. Use the normal authorization, suppression, quota and idempotency checks. For a later separately authorized controlled pilot, require individually consented internal operator slots stored outside source, an approved route, template and app flag. Customer addresses, marketing, OTP/reset/verification mail and attachments are outside this decision. No actual brand or live cohort is selected.

**Stop immediately** on any wrong recipient/tenant/route, unauthorized or duplicate handoff, suppressed-recipient handoff, scope leak, unexpected bounce/complaint, Unknown outcome, new feedback DLQ entry, or inability to prove exclusive dispatch. Stop if expected feedback is missing **300 seconds** after acceptance or the scope reaches an existing Sev-1/Sev-2 queue or feedback threshold. The existing queue-age threshold is **p95 above 300 seconds for 5 minutes**. Local rehearsal may drive time with a test clock. The window passes only when every synthetic slot reconciles and no stop condition fires.

**Rollback authority and steps to approve.** Saransh Dwivedi is the accountable stop, rollback and restart owner, with backend-oncall handling dispatch and platform-ops handling feedback when assigned. The operator can halt the affected scope immediately. Pause new admission and disable the canary flag. Reconcile durable attempt, quota and queue evidence and keep old-route callbacks active. Re-enable only the previously verified, exclusive route for new or provably unsent in-scope work after the owner reviews evidence. Preserve Accepted records and quarantine Unknown records with no resend, failover or route rewrite. Keep pause in place if route identity cannot be verified. Record actor, scope, before/after route versions, decision time, redacted counts and evidence. Restart requires a separately recorded owner decision.

## Queue after approval

1. MLR-0008 records this decision in `autopilot/projects/mailer/backend/discovery/DataClassification.md`.
2. MLR-0009 records the approved safety plan in `autopilot/projects/mailer/backend/discovery/PilotSafetyPlan.md` after MLR-0008 reaches independently reviewed Done.
3. MLR-0133, then MLR-0134, run on the existing 15-minute Gemini scheduler using their exact briefs and independent review. MLR-0086 and MLR-0119 are already Done. Optional attachments, the cross-tenant regression suite and the live readiness dossier retain their other gates.

## Mailer references

- [Core contract](../../docs/CORE_CONTRACT.md)
- [App planning and ownership record](../../backend/discovery/AppOwnerConfirmations.md)
- [Seed approval plan](../../backend/operations/SeedApprovalPlan.md)
- [Incident runbook](../../backend/operations/IncidentRunbook.md)
- [Route migration runbook](../../backend/operations/RouteMigrationRunbook.md)
- [Existing local retention selection](../../../../../services/mailer/src/Mailer.Application/Privacy/RetentionPolicy.cs)
