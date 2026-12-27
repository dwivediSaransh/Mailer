# Controlled Seed Request and Approval Checklist (MLR-0113)

Parent V3: 04.08 (2/2). Priority: P0. Wave: W2. Target role: A03.
Gate: `LOCAL_ENTRY`. Local fake/mock only; this is a planning record, not an execution.

## Scope and authority

- Artifact: `autopilot/projects/mailer/backend/operations/SeedApprovalPlan.md` (this file).
- Scope: exactly one file. No application, infrastructure, ledger, view, claim or receipt changes are part of this story.
- Hard dependency `MLR-0112` is independently accepted Done; its output `SesSetupPlan.md` is the configuration/DNS predecessor and is read here. Its commit is `909a4d4` on `feature/mailer-core`.
- This document defines prerequisites, caps, feedback expectations, abort rules and sign-off for a future **owner-approved** controlled seed send. It does **not** authorize sending mail, calling AWS, writing DNS, creating resources, or storing real addresses in the repository, logs or evidence.
- Per `autopilot/projects/mailer/docs/CORE_CONTRACT.md`: all local runs use `.invalid` fixtures with fake/mocked SES; trusted feedback is normalized into an append-only scoped ledger, deduplicated by source namespace; unmatched/forged events are quarantined; late complaints block future sends without erasing prior facts; controlled sends require an explicit owner gate beyond `LOCAL_ENTRY`.

## 1. Named approved test recipient policy (`SEED-INTERNAL-v1`)

- **Scope:** only explicitly pre-consented internal operator mailboxes owned by the project team. No customer, external, unconsented, or test-company addresses are permitted.
- **Named slots:** recipients are addressed only by opaque slot identifiers — `${SEED_RECIPIENT_SLOT_1}`, `${SEED_RECIPIENT_SLOT_2}`, `${SEED_RECIPIENT_SLOT_3}` — resolved at runtime from an external, access-controlled parameter/secret store. Slot names are the only recipient reference in this artifact.
- **Zero literal addresses:** recipient addresses never appear in tracked files, commit messages, logs, test outputs, TRX files or autopilot evidence. A repository hygiene scan rejects any address token outside `.invalid`/fixture syntax; such a scan is a precondition for any non-local run.
- **Suppression pre-check:** every seed request still passes `DispatchAdmission` / `SuppressionPolicy` (CORE_CONTRACT, `services/mailer/src/Mailer.Application/Dispatch/SuppressionPolicy.cs`), so a prior bounce or complaint on a slot blocks that slot immediately. Consent does not bypass suppression.
- **Local substitution:** offline/fixture runs use `.invalid` addresses; any simulator or provider test address is supplied by an external parameter (for example `${SES_SIMULATOR_BOUNCE_SLOT}`) and is never embedded in this document.

## 2. Send cap and rate limits

| Control | Value / placeholder | Enforcement layer |
| --- | --- | --- |
| Total run cap (`${SEED_MAX_MESSAGES}`) | `<= 10` messages per approved seed window | Owner-approved run config plus Mailer quota reservation before admission |
| Per-recipient cap | `1` message per slot per scenario | Idempotency key plus recipient-slot guard; a replay returns the original message id |
| Rate cap | `<= 1` message per second | Worker dispatch pacing |
| Template scope | Approved immutable transactional seed template only | `POST /v1/messages` template check; no raw MIME, marketing, OTP or attachment path |
| Expiry | Short TTL, `<= 15` minutes from admission | `POST /v1/messages` expiry bound; worker expiry re-check before handoff |
| Quota / dedupe | One reservation per accepted request; identical namespace/key/canonical hash replays without a second reservation | `DispatchAdmission`, `ReplayPolicy`, `IntakeLimits` |
| Abort trigger | Any live-slot bounce/complaint, feedback timeout, DLQ/dedupe anomaly, or failed verification | This plan's abort criteria (section 5) |

Cap values are planning constraints for a future run; this story does not configure or verify them.

## 3. Expected feedback and verification signals

For each controlled slot (and for local simulator/fixture runs with `.invalid` addresses):

1. **Admission:** `POST /v1/messages` returns `202` with a logical `messageId`. A replay with the same namespace/key/canonical hash returns the same id without a second quota reservation; a changed hash returns `409`. Foreign or unauthenticated access is refused (`401`/`403`), and a foreign id read is `404`.
2. **Transport handoff:** the worker claims a durable fenced lease under an immutable route version, passes final admission (pause, suppression, expiry), and records `AcceptedByTransport` (or `Unknown` on timeout/crash — never a blind resend).
3. **Provider feedback (SNS -> SQS -> Feedback Ledger):**
   - Expected happy path: `Send` followed by `Delivery`, normalized into the append-only scoped ledger and deduplicated by source namespace.
   - Expected negative path (authorized simulator): `Bounce` or `Complaint` recorded once; a later attempt to that slot is `PolicyBlocked` by `SuppressionPolicy` while prior facts remain intact. A late complaint blocks future sends and does not erase earlier facts.
   - Unmatched or forged events are quarantined; a DLQ message or ledger anomaly is an abort condition, not a normal retry.
4. **Scoped read:** `GET /v1/messages/{id}` returns scoped, masked status with no provider-internal fields or leaked addresses; foreign credentials receive `404`.
5. **No inbox claim:** provider acceptance is not inbox delivery; the plan records `Accepted` and feedback facts separately.

## 4. Abort criteria and rollback

Abort immediately and halt further seed dispatches when any of the following occur:

- Any unexpected `Bounce` or `Complaint` on a live internal seed slot.
- A `Send` event missing, or `Delivery` / `Bounce` feedback not received within `${SEED_FEEDBACK_TIMEOUT_SECONDS}` (planning default: `300` seconds).
- The feedback DLQ (`${SQS_DLQ_ARN}`) receives any message, or ledger dedupe/quarantine behavior is anomalous.
- Configuration set `${CONFIGURATION_SET}` or DKIM / MAIL FROM verification is not `SUCCESS`.
- Quota reservation or idempotency replay behaves unexpectedly (duplicate reservation, 409 where a replay was expected, etc.).

**Abort action:**

1. Pause the active route via `RoutePauseService` — in-flight `AcceptedByTransport` cannot be recalled, but no new attempts are admitted.
2. Disable the controlled-send feature flag and revoke the temporary seed IAM permission.
3. Preserve all append-only ledger facts and SNS/SQS/DLQ evidence (redacted of literal addresses) for post-mortem.

**Rollback:** stop new dispatches (pause/disable), then re-point only safe unsent attempts to the previously verified route version as rehearsed in MLR-0111 (`RouteMigrationRunbook.md`). Do not move `Unknown` or accepted work, never resend to compensate, and never fail over on a post-handoff timeout. Keep the identity and configuration set intact for a rollback window before any separate decommission action. DNS rollback is a separate DNS-owner change record and approval, never folded into an application rollback.

## 5. Permissions and approval checklist

Before any controlled seed run is authorized (outside `LOCAL_ENTRY`):

- [ ] **MLR-0112 plan reviewed:** `SesSetupPlan.md` placeholders resolved in external configuration; identity, DKIM, custom MAIL FROM, SPF and DMARC prerequisites verified by the DNS owner.
- [ ] **Owner gate signed:** explicit owner approval recorded for the controlled-send gate, separate from `LOCAL_ENTRY`.
- [ ] **Least-privilege IAM:** a temporary seed execution role scoped to `${CONFIGURATION_SET}`, `${SENDER_DOMAIN}` and `${SQS_QUEUE_ARN}` (no wildcard resource permissions); no long-lived access keys.
- [ ] **Consent and redaction verified:** written consent for each named internal `${SEED_RECIPIENT_SLOT_*}`; hygiene scan confirms zero literal addresses in repo, logs and evidence.
- [ ] **Parent `04.08` boundary check:** the declarative plan for SES account/region/config-set, identity verification, event topics/queue, quotas/suppression and DNS diffs (placeholder variables where discovery is missing), plus seed recipient consent, cap, rollback, related AWS actions and predicted costs, is documented; static IaC and simulator fixtures validated only — no provider calls, resource creation, DNS writes or email.
- [ ] **Static validation only:** IaC and simulator fixtures are checked statically; no provider credentials are used and no live resource is created by this story.

## 6. Parent `04.08` completion boundary coverage

| Boundary requirement | Status in this deliverable |
| --- | --- |
| Declarative SES account/region/config-set | Covered by `SesSetupPlan.md` section 1/3 with placeholders; this checklist confirms it is a plan record, not execution |
| Identity verification | Covered by `SesSetupPlan.md` section 3 (verification prerequisite, DKIM/SPF/DMARC/MAIL FROM) |
| Event topics/queue | Covered by `SesSetupPlan.md` sections 3/4 and CORE_CONTRACT (feedback pipeline, dedupe/quarantine, DLQ abort) |
| Quotas/suppression | Covered by `DispatchAdmission`/`SuppressionPolicy` and the cap table above |
| DNS diffs | Covered by `SesSetupPlan.md` section 3.2/6 as DNS-owner approvals; not executed here |
| Seed recipient consent, cap, rollback | Sections 1, 2 and 4 above; consent per named slot, cap per section 2, rollback per section 4 |
| Related AWS actions | Enumerated only as prerequisites/permissions; none executed by this story |
| Predicted costs | Covered by `SesSetupPlan.md` section 5 (formula plus worked example, planning assumptions, not a quote) |
| Validation allowed | Static IaC and simulator fixtures only; no provider calls, resource creation, DNS writes or email |

If any boundary requirement were missing, this story would block and request a scoped child rather than mark the parent fulfilled from superficial checks.

## 7. Source and decision references

Read, not modified:

- `autopilot/projects/mailer/backend/operations/SesSetupPlan.md` — MLR-0112 configuration/DNS predecessor (commit `909a4d4`).
- `autopilot/projects/mailer/docs/CORE_CONTRACT.md` — V4 invariants, ledger dedupe/quarantine, fake/mocked local defaults, explicit owner gates.
- `autopilot/projects/mailer/backend/operations/RouteMigrationRunbook.md` — safe failback rehearsal (MLR-0111).
- `services/mailer/src/Mailer.Application/Dispatch/DispatchAdmission.cs`, `SuppressionPolicy.cs`, `ReplayPolicy.cs`, `RetryPolicy.cs` — admission, suppression, idempotency and retry policy facts.
- `services/mailer/src/Mailer.Application/Feedback/EventLedger.cs`, `StatusProjector.cs` — append-only scoped ledger and masked status facts.
- `services/mailer/src/Mailer.Application/Routing/RoutePauseService.cs`, `RouteSelectionService.cs` — pause and route-version behavior.
- `services/mailer/src/Mailer.Api/Endpoints/MessageIntakeEndpoints.cs`, `MessageStatusEndpoints.cs` — `202`/`409`/`404` and scoped read contract.

Decision: no application or infrastructure code change is required for this story. The guards above already enforce the intended fail-closed behavior; the deliverable is the controlled seed request/approval checklist plus the boundary coverage record. Changing code now would expand scope beyond the declared file.

## 8. Verification

Commands actually run from `C:\Projects\Mailer` on `feature/mailer-core`:

```text
git add -- autopilot/projects/mailer/backend/operations/SeedApprovalPlan.md
git diff --check
git diff --cached --name-only
git diff --check (recheck after this edit)
```

Actual results:

- `git diff --check`: exit `0`, no whitespace errors (only LF-to-CRLF conversion warnings for pre-existing backlog files, unrelated to this scope).
- `git diff --cached --name-only`: exactly `autopilot/projects/mailer/backend/operations/SeedApprovalPlan.md`.
- `git status --short -- autopilot/projects/mailer/backend/operations/`: only this new file; no pre-existing edits in the directory.
- Forbidden-content scan: no email-like matches, no 12-digit AWS account IDs, no `AKIA`/`ASIA` keys, no secret or private-key markers.
- `git diff --stat`: one new file, sized against the checklist below (recorded at commit).

Artifact review checklist against the brief:

- [x] Named approved test recipient policy (`SEED-INTERNAL-v1`), cap, expected feedback, abort and permissions present.
- [x] No literal recipient or provider addresses; opaque slots and external parameters used.
- [x] Scope stated: one artifact; no code, ledger, view, claim or receipt changes.
- [x] Parent `04.08` boundary coverage documented as a table, with static-IaC/simulator-only validation.
- [x] Placeholder values are explicit and non-real; no credentials, account IDs or live domains.
- [x] Independent review is required; no placeholder approval is claimed here.

## 9. Forbidden-content scan

Actual scan results on the final file (run before commit):

- Email-like token scan (local part, at-sign, domain and TLD sequence): **no matches**.
- 12-digit AWS account IDs, `AKIA`/`ASIA` key prefixes, secret-key markers and private-key blocks: **no matches**.
- Therefore no literal recipient, provider, account, credential or live-domain token is present. Slots and provider references are opaque parameters (`${...}`), and simulator addresses are supplied externally, never embedded.

## 10. Known gaps / not claimed

- Local fixture evidence only; real SES, DNS verification, live Mailer API/worker, real delivery and production cost measurement are outside this task and untested.
- Placeholder identities, region, configuration set and simulator slots are unverified; filling them requires the owner approvals named in section 5.
- Pricing figures in `SesSetupPlan.md` are planning assumptions, not AWS quotes or a committed budget.
- IAM policies, configuration sets, verified identities and DNS records are not created or modified by this story; they are prerequisites for a later, separately approved activation.
- No controlled seed send, AWS call, DNS write or live feedback ingestion was executed.

## Files and commit

- This story changes exactly one file: this plan.
- The commit message carries the story ID and records the HEAD revision passed to `submit`. Pre-existing unstaged backlog edits and untracked `clients/typescript/dist`/`node_modules` are outside this story and are not touched.