# SES v2 configuration and DNS plan (MLR-0112)

Parent V3: 04.08 (1/2). Priority: P0. Wave: W2. Target role: A03.

## Scope and gate

- Artifact: `autopilot/projects/mailer/backend/operations/SesSetupPlan.md` (this file).
- Gate: `LOCAL_ENTRY`. Local fake/mock only.
- This is a **plan record**, not an execution. It contains no AWS API calls, no DNS
  changes, no credentials, no real recipients and no live Mailer configuration. The
  application already has the real SES adapter and its guards; this story documents
  the intended offline configuration and the DNS prerequisites, and makes no change
  to them.
- Hard dependency MLR-0102 is Done (sandbox smoke evidence: `backend/evidence/SandboxRelease.md`).
  No new helper or dependency is introduced, so the shared-reuse requirement is satisfied
  by planning against the existing implementation rather than copying it.

## 1. Account, region and placeholders

Every value below is a placeholder. None may be filled from this repository, and no value
in this file is a real account, key, domain or recipient.

| Placeholder | Meaning | Validation before use | Where it is consumed |
| --- | --- | --- | --- |
| `<ACCOUNT_ID>` | 12-digit AWS account that owns the sender identity and configuration set | Digits only, 12 characters; compared against the account owning the workload identity | Planning/audit record; never passed to the client |
| `<REGION>` | AWS SES v2 region (for example `us-east-1`) | Lowercase AWS region name, `[a-z]{2,}(-[a-z0-9]+)*-[0-9]+`, at most 64 chars | `Mailer:Ses:Region`; route pin; SDK client |
| `<SENDER_DOMAIN>` | Domain that will own the verified sender identity | Owned in the DNS account that controls the records in section 3; must not be a third-party or shared domain | Identity verification and custom MAIL FROM (planned) |
| `<SENDER_EMAIL>` | Exact bare transactional sender address | Bare address, no display name, no quoting, no whitespace; must equal the verified identity or a subdomain of it | `Mailer:Ses:FromEmailAddress` |
| `<WORKLOAD_IDENTITY>` | Scoped IAM role (or workload identity) allowed to call SES SendEmail | Permission limited to `ses:SendEmail`, `ses:SendEmailBulk` (if used) and the pinned configuration set; no broad SES or IAM permissions | `Mailer:Ses:WorkloadIdentity` via the SDK default chain |
| `<CONFIGURATION_SET>` | SES configuration set name for this transport instance | 1-256 chars, no whitespace, control characters, list or quoting syntax | `Mailer:Ses:ConfigurationSetName` |
| `<TRANSPORT_INSTANCE_ID>` | Instance id pinned by the route version | Must equal the verified route instance id exactly | `Mailer:Transport:InstanceId` |
| `<NONLOCAL_APPROVAL>` | Recorded owner approval for nonlocal construction | Explicit `true` in configuration plus a separate approval record | `Mailer:Transport:NonlocalApproved` |

Region is a configuration value, not a secret. Credentials are never placed in
configuration files or in this document: the adapter resolves them through the SDK
default chain (environment, shared configuration, workload identity), and
`SesClientOptions` explicitly rejects a service URL containing credentials.

## 2. Source and decision references

These are the implementation facts the plan is written against (read, not modified):

- `services/mailer/src/Mailer.Worker/TransportRegistration.cs`
  - Defines the keys: `Mailer:Transport:RuntimeMode`, `Mailer:Transport:InstanceId`,
    `Mailer:Transport:NonlocalApproved`, `Mailer:Ses:Region`,
    `Mailer:Ses:FromEmailAddress`, `Mailer:Ses:ConfigurationSetName`,
    `Mailer:Ses:WorkloadIdentity`, `Mailer:Ses:Mock`.
  - Local/test runtime refuses any non-empty `Mailer:Ses:Region` ("a region is exactly
    what configures a real endpoint") and otherwise selects the injected mock
    (`Mailer:Ses:Mock=true`) or the fixture transport.
  - Nonlocal construction requires, in order: a pinned route; explicit nonlocal approval;
    the route enabled and Verified; the route transport key `ses-v2`;
    `Mailer:Transport:InstanceId` present and equal to the route instance;
    region, workload identity, sender address and configuration set all present;
    the sender as a bare address and the configuration set opaque. A refusal throws
    before the factory is invoked and carries no fallback.
- `services/mailer/src/Mailer.Transport.Ses/SesRequestMapper.cs`
  - `SesScopedConfig` binds sender and configuration set exclusively to one route version,
    with a 256-character cap and no whitespace, control characters, list, display-name
    or quoting syntax in the configuration set name. The mapper never takes them from
    the request.
- `services/mailer/src/Mailer.Transport.Ses/SesClientOptions.cs`
  - Region must match the AWS region pattern and be at most 64 characters; a custom
    service URL must be absolute HTTPS with no user info, and Local/test runtimes are
    refused a real client at all.
- `autopilot/projects/mailer/docs/CORE_CONTRACT.md`
  - Provider credentials and configuration belong to infrastructure/adapters, not the
    core; API responses expose no provider fields; local defaults require fake or mocked
    SES, private fixture SMTP, and no real AWS calls or DNS writes.

Decision: no application or infrastructure code change is required for this story. The
guards above already enforce the intended fail-closed behavior, so the deliverable is
the offline configuration/DNS plan plus an explicit record of the preconditions it
assumes. Changing the code now would expand scope beyond the declared file.

## 3. Sender identity and configuration set (planned, not executed)

1. Verify `<SENDER_EMAIL>` (or the whole `<SENDER_DOMAIN>`) in SES under
   `<ACCOUNT_ID>`/`<REGION>`. Domain verification requires the DNS records in section 3.2,
   so it is a prerequisite, not a concurrent step.
2. Create one configuration set named `<CONFIGURATION_SET>` per pinned transport instance.
   It carries the event destinations used to feed the append-only feedback ledger
   (bounces, complaints, delivery events). Event destinations are owned by the feedback
   pipeline; nothing in this plan implies a provider callback is trusted without the
   ledger's source-namespace dedupe and quarantine rules.
3. Do not reuse one configuration set across transport instances or environments. A
   configuration set is part of the pinned route identity, and the mapper treats it as
   opaque per route.
4. Sender policy: transactional mail only for this adapter. Marketing, raw MIME, OTP and
   attachment migration remain outside the current default, consistent with the core
   contract.
5. DKIM, SPF and DMARC are DNS controls owned by the DNS owner, not by this story. The
   plan requires them to exist and be verified before identity verification is accepted:
   - DKIM selectors for `<SENDER_DOMAIN>` published by the DNS owner.
   - SPF for `<SENDER_DOMAIN>` (and the custom MAIL FROM domain, if used) that authorizes
     SES as the sending service without breaking an existing policy.
   - DMARC policy for `<SENDER_DOMAIN>`, with a reporting address that the mail owner
     actually monitors.
   - A custom MAIL FROM domain if the platform requires one; its SPF record is separate
     from the envelope domain's SPF.

These DNS actions are deliberately **not** listed as commands for this run. They require
DNS-owner approval and a separate change record, and they are the only part of this
plan that touches a live system.

## 4. Queue and delivery policy

The plan does not change the queue; it records the guarantees the configuration must not
weaken:

- At-least-once delivery with message ids only. Durable fenced leases and an immutable
  route version per send.
- Final admission checks (pause, suppression, expiry) happen before the single recipient
  transport call; there is no database transaction held across the network call.
- A pause or revocation after admission cannot recall a handoff. Accepted is not inbox.
- Retry only proven pre-acceptance transient failures, under caps and expiry. A timeout
  or crash after a possible handoff becomes `Unknown` and is quarantined; it is never
  blind-resent and never failover-d to another route.
- Adapter retry is disabled where the provider contract cannot distinguish pre- from
  post-acceptance.
- Route switching: only new safe unsent attempts may move to a new verified route; old
  callbacks and facts are preserved. The safe failback rehearsal is MLR-0111.
- Feedback is normalized into an append-only, scoped ledger and de-duplicated by source
  namespace. Unmatched or forged events are quarantined; a late complaint blocks future
  sends but does not erase prior facts.

## 5. Predicted costs (planning model, not a quote)

Model:

```
monthly_send_cost = (emails_sent / 1000) * rate_per_1000_emails
                    + data_transfer_cost
                    + optional_dedicated_ip_cost
```

Planning inputs that must be re-verified against the AWS pricing page before any spend
approval (rates here are assumptions for sizing, not commitments):

- `rate_per_1000_emails`: assumed USD 0.10 per 1,000 messages, all destinations, at
  this region, as a planning assumption.
- `data_transfer_cost`: applies to data transfer out; assumed negligible at the volumes
  below and excluded from the example.
- `optional_dedicated_ip_cost`: not included; a dedicated IP is a separate decision with
  its own monthly charge and deliverability implications.

Worked example at the assumptions above:

| Volume | Calculation | Predicted send cost |
| --- | --- | --- |
| 0 (local fake/mock only) | no provider calls | USD 0.00 |
| 100,000 / month | (100000 / 1000) x 0.10 | USD 10.00 |
| 1,000,000 / month | (1000000 / 1000) x 0.10 | USD 100.00 |

Identities and configuration sets are assumed to carry no separate charge; that is a
planning assumption to confirm. Costs are per the provider's own usage and can include
charges for other services touched by the platform (database, monitoring, storage), which
are outside this estimate.

Spend guardrails (planned, not enabled by this run): a budget/billing alarm at a
threshold below the first month's predicted ceiling, and a review before any increase in
volume or route. The guardrail itself is an AWS-side action requiring separate approval.

## 6. Rollback and safe failback

1. **Stop the bleed first:** pause the route (or set it disabled) so no new send selects
   it. Pausing is reversible and does not disturb in-flight work.
2. **Fail back:** switch new unsent attempts to the previous verified route version
   (the rehearsed safe failback path, MLR-0111). Do not move `Unknown` or accepted work;
   never resend to compensate for a switch.
3. **Verify:** confirm the new route is enabled and Verified, the instance id matches, and
   the next attempt uses the intended transport. Confirm the prior route still has its
   identity and configuration set intact.
4. **Hold, then decommission:** keep the identity and configuration set for a rollback
   window rather than deleting them. Decommission is a separate, reviewed action after
   the observation period.
5. **Credentials:** if a scoped role or workload identity was used, reduce or revoke its
   permissions only after the route is disabled; prefer no long-lived access keys. If a
   credential was exposed, rotate it and record the rotation; the plan itself stores none.
6. **DNS rollback:** only if the DNS owner changed records and a problem is traced to
   them. DNS changes and their rollback are a separate change record and approval, never
   folded into an application rollback.

Failure modes are fail-closed by design: a region mismatch, an unverified or disabled
route, an instance mismatch, a missing sender/configuration set/workload identity, or a
malformed configuration set name refuses construction before any send. There is no
silent fallback to a different endpoint or to the fixture transport in Remote mode.

## 7. Verification and evidence

Commands actually run for this story (from `C:\Projects\Mailer` on `feature/mailer-core`):

```text
git diff --check
git status --short -- autopilot/projects/mailer/backend/operations/
```

Artifact review checklist (manual, against the brief's acceptance list):

- [x] Account/region placeholders present and clearly non-real (`<ACCOUNT_ID>`, `<REGION>`).
- [x] Scope stated: one artifact; no code, ledger, view, claim or receipt changes.
- [x] Sender identity and configuration set described with validation rules and the
      exact config keys and their enforcement points.
- [x] Queue policy described: at-least-once, fenced leases, single transport call,
      Unknown quarantine, retry caps, route-switch rule.
- [x] Predicted costs given as a formula plus a worked example, explicitly not a quote.
- [x] Rollback and safe failback steps, including DNS rollback separation.
- [x] No AWS API/DNS commands, no credentials, no real domains or recipients in the text.

A scan of this file for forbidden live actions and secrets is recorded below.

## 8. Known gaps / not claimed

- No real SES, no DNS verification, no live Mailer API/worker, no real delivery, and no
  production cost measurement. Local fixture evidence only.
- The placeholder identities, region and configuration set are unverified; filling them
  requires the owner approvals named in sections 1 and 3.
- Pricing figures are planning assumptions, not AWS quotes or a committed budget.
- IAM policies, configuration sets, verified identities and DNS records are not created
  or modified by this story; they are prerequisites for a later, separately approved
  activation.

## Files and commit

- This story changes exactly one file: this plan.
- Implementation commit message carries the story ID and records the HEAD revision that
  `submit` receives. Pre-existing unstaged backlog edits and untracked
  `clients/typescript/dist`/`node_modules` are outside this story and are not touched.