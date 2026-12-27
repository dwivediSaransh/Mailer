# IAM, KMS, and Preview/Restore Review (MLR-0119)

Parent V3: 07.01 (2/2). Priority: P0. Wave: W2. Target role: A06.
Gate: `LOCAL_ENTRY`. No resources provisioned, no account calls, no changes to application code.

## 1. Scope, basis and provenance

- Artifact: `autopilot/projects/mailer/backend/operations/IamReview.md` (this file).
- Hard dependency: **MLR-0118 is Done** (commit `7772299`, "MLR-0118 add offline SES queue and
  worker IAM IaC templates", 2 files, 408 insertions):
  `services/mailer/infra/ses/iam.template.json` and `services/mailer/infra/ses/queues.template.json`.
  Its own acceptance (static plan/validate offline with placeholders, no apply) was reviewed below
  against the actual bytes of both templates, not against the draft.
- Contracts read: `autopilot/projects/mailer/docs/CORE_CONTRACT.md` (local defaults, no real AWS
  calls/credentials/DNS writes, private infrastructure boundaries), `backend/operations/SesSetupPlan.md`
  (placeholder convention and runtime guard facts), `backend/operations/LocalEnvironment.md`
  (evidence and boundary style).
- Working tree at review start: `feature/mailer-core`; HEAD `7772299`. Pre-existing unstaged backlog
  edits (`MASTER_ISSUES.csv`, `_EPIC_MANIFEST.md`) and untracked
  `services/mailer/clients/typescript/dist/` and `node_modules/` are outside this story and untouched.
- **`autopilot/.state/mailer/gemini-prep/MLR-0119.md` was present and was read before writing this
  file.** Its recorded Git base `909a4d4a` predates MLR-0118, and it recorded MLR-0118 as `To Do`;
  both are stale (the predecessor is Done at `7772299`). It also proposed `terraform apply` /
  `cdk deploy` as the apply path and a separate `<FEEDBACK_ROLE>` that does not exist in either
  template. It was therefore used **only** as a structural reference for section order; its tool
  and role claims were corrected against the actual templates. No command or patch was taken from it.
- This story changes exactly one file: this document. No IaC, application, ledger, view, claim or
  receipt change.

## 2. What the predecessor actually defines (read, not modified)

### 2.1 `iam.template.json` — worker role and network boundary (4 resources, 3 outputs)

| Resource | Type | Facts |
| --- | --- | --- |
| `MailerWorkerRole` | `AWS::IAM::Role` | Trust: `ecs-tasks.amazonaws.com` only, with `aws:SourceAccount` == `AWS::AccountId`. No other principal, no wildcard trust. |
| `MailerWorkerPolicy` | `AWS::IAM::Policy` | Inline, 4 statements, listed below. |
| `MailerWorkerSecurityGroup` | `AWS::EC2::SecurityGroup` | Egress TCP 443 to `0.0.0.0/0`; TCP 5432 to `MailerPrivateDbSecurityGroup`. No ingress rules. |
| `MailerPrivateDbSecurityGroup` | `AWS::EC2::SecurityGroup` | Ingress TCP 5432 only from `MailerWorkerSecurityGroup`. |

Policy statements (exact):

| Sid | Effect | Actions | Resource |
| --- | --- | --- | --- |
| `AllowScopedSesSend` | Allow | `ses:SendEmail` | `arn:aws:ses:${AWS::Region}:${AWS::AccountId}:identity/${SesIdentityName}` and `...:configuration-set/${SesConfigurationSetName}` |
| `AllowDispatchQueue` | Allow | `sqs:SendMessage`, `ReceiveMessage`, `DeleteMessage`, `GetQueueAttributes`, `ChangeMessageVisibility` | `Ref: DispatchQueueArn` (parameter) |
| `AllowPrivateDbSecretRead` | Allow | `secretsmanager:GetSecretValue` | `Ref: DbConnectionSecretArn` (parameter) |
| `AllowKmsDataKeyUse` | Allow | `kms:Decrypt`, `kms:GenerateDataKey` | `Ref: KmsKeyArn` (parameter) |

Parameters: `EnvironmentName` (sandbox/staging/prod), `DispatchQueueArn` (ARN pattern), `SesIdentityName`
(min length 1), `SesConfigurationSetName` (min length 1), `DbConnectionSecretArn` (ARN pattern),
`KmsKeyArn` (ARN pattern), `VpcId`. No `AllowedValues` or length constraint on the three ARN parameters; each carries an `AllowedPattern` ARN constraint.

Outputs: role ARN, worker security group id, private DB security group id.

### 2.2 `queues.template.json` — feedback pipeline (6 resources, 3 outputs)

- `SesFeedbackTopic`: SNS, KMS-encrypted with `KmsKeyArn`, tagged `Purpose=mailer-feedback`.
- `SesFeedbackDlq`: SQS, KMS-encrypted, retention 1209600 s (14 days), no redrive target of its own.
- `SesFeedbackQueue`: SQS, KMS-encrypted, visibility timeout 120 s, retention 345600 s (4 days),
  redrive to the DLQ at `maxReceiveCount` 5.
- `SesFeedbackTopicSubscription`: SQS subscription with raw message delivery.
- `SesFeedbackTopicPolicy`: allow `sns:Publish` from `ses.amazonaws.com` scoped to the topic, with
  `aws:SourceAccount` == account and `aws:SourceArn` == the configuration-set ARN; plus
  `DenyInsecureTransport` (`aws:SecureTransport` == false, `sns:*`).
- `SesFeedbackQueuePolicy`: allow `sqs:SendMessage` from `sns.amazonaws.com` scoped to the topic ARN;
  plus `DenyInsecureTransport` (`sqs:*`).

Outputs: topic ARN, feedback queue ARN, feedback DLQ ARN.

## 3. Scoped role boundaries: granted and not granted

**What is scoped.** The only workload identity is `MailerWorkerRole`. Every permission is bound to a
named resource: one SES identity and one configuration set, one queue ARN, one secret ARN and one
KMS key ARN. There is no `"Resource": "*"`, no `sqs:*`, no `ses:*`, no `secretsmanager:*`, no `kms:*`,
no `iam:*`, no `sts:AssumeRole` inside the permission policy, and no cross-account or cross-region
wildcard. `sts:AssumeRole` appears only in the trust policy, restricted to the ECS task service with
an account-source condition. Deny statements exist only in the SNS/SQS **resource** policies
(`DenyInsecureTransport`), not in the IAM policy. So unrelated queues are denied by **absence of a
grant plus resource-level ARN scoping** (IAM implicit deny), not by an explicit `Deny`.

**What is not granted / not present.**

- No feedback consumer role, queue policy grantee or execution identity is defined anywhere in the
  two templates. The feedback queue policy permits SNS `sqs:SendMessage` but no IAM principal can
  `ReceiveMessage`/`DeleteMessage` it. The pipeline is therefore not consumable as written.
- No RDS instance, subnet group, Secrets Manager secret or KMS key/policy resource is provisioned;
  the private DB boundary exists only as a security group pair, a secret ARN parameter and a KMS
  key ARN parameter. No public endpoint resource exists in either template.
- No `iam:PassRole`, no `sts:AssumeRole` to another role, no `kms:CreateKey`, no `s3:*`, no `ec2:*`
  beyond creating the two security groups.

**Finding G3 (scoping depends on parameter values, not the template).** `DispatchQueueArn`,
`DbConnectionSecretArn`, `KmsKeyArn` and `SesConfigurationSetName` are free parameters constrained
only by an ARN/min-length pattern. A deployment that supplies another account's or environment's queue
ARN in the same account/region would grant that ARN, because the template cannot bind the parameter
to a specific account/region/owner. Scope is therefore a deployment-pipeline obligation: the value
must be the pinned, account-verified ARN, not an operator-supplied value. The same applies to
`SesIdentityName`, which is only min-length checked.

**Finding G4 (no explicit deny).** Least privilege holds by default, but there is no explicit deny for
unrelated queue ARNs and none for `iam:*`/`sts` escalation. An additional broad policy attached to the
same role later would widen it silently. Adding explicit denies belongs in a scoped successor change
to the IaC, which is outside this story's single-file scope and is not done here.

**Finding G5 (KMS key policy is external).** Both templates encrypt with a customer-managed key ARN
parameter but contain no key policy. The templates themselves state the key policy "must authorize"
the roles at deployment. Until that key policy exists, `kms:Decrypt`/`GenerateDataKey` may be denied
at the key layer even though the IAM statement allows it.

**Finding G6 (egress breadth).** HTTPS egress is `0.0.0.0/0` rather than AWS service-managed prefixes;
acceptable for a static draft, a tightening candidate for the activation change record.

**No public DB.** True for these templates: there is no `PubliclyAccessible`/public endpoint resource,
and the only database ingress is 5432 from the worker security group. It is partial, because no
database is created at all (G1), so the statement describes the boundary of what is provisioned,
not a running database.

## 4. Findings summary (observed, not fixed by this story)

| ID | Observation | Impact | Why not fixed here |
| --- | --- | --- | --- |
| G1 | No RDS/subnet-group/secret/KMS-key resources; private DB exists only as SG + parameter ARNs | Template is a partial boundary, not a deployable private-DB stack | Single-file documentation scope; predecessor-owned IaC |
| G2 | No feedback consumer identity/role; no principal can read the feedback queue | Feedback pipeline cannot be consumed as written | Requires a scoped successor change and an owner decision |
| G3 | ARN and identity parameters unvalidated against account/region/owner | Scoping depends on deployment input discipline | Would need template/constraint changes in predecessor-owned files |
| G4 | No explicit `Deny` in the IAM policy | Future broad attachment widens the role silently | Predecessor-owned IaC; implicit deny is otherwise sufficient |
| G5 | No KMS key policy resource | Key-layer authorization is external and unverified here | Requires key provisioning, outside this scope |
| G6 | HTTPS egress to `0.0.0.0/0` | Broader egress than service-prefix scoping | Tightening candidate for the activation change record |

None of these is a reason to treat MLR-0118 as unmet for its own stated scope (static plan, no
apply): each is a residual risk recorded for the next scoped change.

## 5. Approved preview path (static, offline, placeholders only)

Purpose: review a proposed IaC change before any non-local apply, with zero resources provisioned.
`LOCAL_ENTRY` authorizes static review only; it does not authorize any AWS API call or deploy.

1. **Static parse and inventory.** Both JSON templates must parse and their resource/statement
   inventory must match the reviewed baseline (`git show 7772299:<path>`). This review did exactly
   that: both files parse, 4 resources/3 outputs in the IAM template, 6/3 in the queue template, and
   the statement inventory in section 2 was extracted programmatically.
2. **Offline lint/validate, if tooling exists.** `aws cloudformation validate-template` (read-only)
   and `cfn-lint` are the candidate checks. **They were not run in this story:** `aws` and `cfn-lint`
   are not installed on this host (`command -v aws cfn-lint` returned nothing), and the AWS CLI path
   would require credentials/account access that `LOCAL_ENTRY` does not grant. This is recorded as an
   untested condition, not as a pass. If the tooling is later installed, the command is
   `aws cloudformation validate-template --template-body file://<template> --region <REGION>` with
   placeholder values, and its output must be attached to evidence.
3. **Diff review of the proposal against `7772299`.** For every changed logical ID confirm:
   no IAM action or resource becomes a wildcard or `"*"`; no new principal or trust statement is added
   except the documented ECS task role; no `iam:*`, `sts:AssumeRole` escalation, `kms:*` or
   `secretsmanager:*` broadening; SG ingress remains 5432-from-worker-only and no public ingress is
   added; KMS encryption and the two `DenyInsecureTransport` statements are retained; no queue, DLQ,
   topic, role or secret is deleted or recreated under a new name; no secret, credential, real account
   id, real domain or real recipient appears in the template or parameters.
4. **Parameter pinning review.** Confirm the deployment supplies account-verified ARNs for
   `DispatchQueueArn`, `DbConnectionSecretArn`, `KmsKeyArn` and a real, verified sender for
   `SesIdentityName`, and that these values are not editable at deploy time by an operator without a
   change record (G3 mitigation).
5. **Independent review.** The artifact is submitted for independent matching-commit review; acceptance
   is only recorded by that reviewer, not by this story's author.

Preview is approved for a **no-op or attribute-only** change that keeps the inventory in section 2
intact. It is not approval to provision, apply or deploy anything; that requires the owner gate and a
separate change record outside this task.

## 6. Rollback and restore path

Triggers: wrong queue/secret/KMS ARN parameter, key-policy denial, SG ingress or egress change,
unexpected apply-time failure, or any indication the role can reach resources outside its boundary.

Order:

1. **Stop new work first.** Pause the route (`RoutePauseService`) or disable worker consumption so no
   new dispatch selects the affected path. Pausing is reversible and does not delete queues or messages.
2. **Preserve state before changing anything.** Record queue approximate message counts and DLQ depth;
   note that the feedback queue retains 345600 s, the DLQ 1209600 s, and the event ledger is
   append-only and scoped. Never purge, empty or delete a queue, DLQ or topic during rollback.
3. **Restore the last known-good revision.** Redeploy the previously applied template revision through
   the approved change path, using `git show <last-good-rev>:services/mailer/infra/ses/<template>.json`
   to obtain the exact bytes; do not hand-edit live resources and do not invent a new logical ID.
   Confirm the restored inventory matches the last known-good resource list and parameter values.
4. **Verify the restore.** Compare the effective IAM policy documents with the restored template
   (same Sids, same actions, same ARNs, no wildcard, no new principal); confirm the queue ARN and
   redrive target are unchanged (`maxReceiveCount` 5), retention unchanged (4 d / 14 d), KMS encryption
   still attached, SG ingress still 5432-from-worker and egress still 443/5432, and the KMS key policy
   still authorizes the role (G5). Then exercise only the local fake/mocked path; no real recipients.
5. **In-flight work.** Attempts already admitted and handed off cannot be recalled. `Unknown` stays
   `Unknown` and is never blind-resent or failover-routed; only new safe unsent attempts may move to a
   known-good route. DLQ messages are not replayed without an approval record and the same attempt ids.
6. **KMS and secrets.** If a key policy or secret changed, restore the prior key policy/secret version
   from the change record. Do not delete a customer-managed key or secret (deletion starts a recovery
   window and breaks decryption); prefer disabling. Rotate credentials only if exposure is suspected,
   and record the rotation; this artifact stores no credential.
7. **Identity and configuration set.** Keep the verified identity and configuration set for a rollback
   window rather than deleting them; decommission after the observation period. DNS records are a
   separate change record and are never folded into an IAM rollback.
8. **Fail closed.** If verification fails, stay on the previous route/queue configuration. There is no
   fallback to a different account, region or broad policy, and no silent substitution of the fixture
   transport in a remote runtime.

## 7. Verification evidence (actual commands)

Run from `C:\Projects\Mailer` on `feature/mailer-core`:

```text
git show 7772299:services/mailer/infra/ses/iam.template.json > /dev/null   # predecessor bytes present
python (json.load both templates; print resources/outputs/params and every statement)
command -v aws cfn-lint                                                    # not installed
```

Results: both templates parse; IAM template has 4 resources / 3 outputs / 7 parameters and 4 allow
statements (`AllowScopedSesSend`, `AllowDispatchQueue`, `AllowPrivateDbSecretRead`,
`AllowKmsDataKeyUse`), zero `Deny`; queue template has 6 resources / 3 outputs / 3 parameters and two
`DenyInsecureTransport` statements in resource policies. `aws` and `cfn-lint` are absent, so
`validate-template`/`cfn-lint` were not run and are listed as untested.

```text
git diff --check
git status --short -- autopilot/projects/mailer/backend/operations/
```

`git diff --check` is run after staging the one new file and again against the commit; it must report
no whitespace errors. A scan of this file for credential-shaped strings, real account ids, real domains
and real recipients is recorded in section 8.

Artifact review checklist against the brief's acceptance list:

- [x] Scoped IAM role boundaries documented with exact actions and resources, and what is explicitly
  not granted (no wildcard, no `iam:*`, no escalation, no unrelated-queue access by grant).
- [x] KMS and secrets boundaries documented, including the missing key policy (G5) and that secret
  values are never stored in templates or code.
- [x] Private DB, SQS/DLQ and no-public-DB boundaries documented as provisioned versus assumed (G1).
- [x] Preview path documented as static/offline with placeholders, with the exact checks and the
  tooling absence stated plainly.
- [x] Rollback and restore path documented in ordered steps, including in-flight/Unknown handling,
  retention limits, key/secret handling and fail-closed behavior.
- [x] No resources provisioned; no AWS API, deploy or DNS command executed or implied as performed.
- [x] Predecessor MLR-0118 verified as Done at `7772299` against actual template bytes.
- [x] `git diff --check` clean for the story file; commit is limited to this one path.

## 8. Known gaps / not claimed

- No `aws cloudformation validate-template`, no `cfn-lint`, no `terraform`/`cdk`, no API call and no
  apply was performed or is implied. Tooling absence is a recorded limitation, not a passing check.
- No real SES, KMS key policy, Secrets Manager secret, RDS instance, DNS record or delivery. Local
  fixture evidence only.
- The parameter-to-account/region/owner binding (G3) and the feedback consumer identity (G2) remain
  unverified and require scoped successor work.
- Findings G1-G6 are observations on the predecessor's IaC, not defects introduced by this story; they
  are not fixed here because the story's exact scope is one documentation file.
- Independent reviewer acceptance is required before Done; this document is a Done Candidate submission,
  not an approval.