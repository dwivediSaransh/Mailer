# Mailer Telemetry and Alert Runbook (MLR-0128)

Parent V3: 07.02 (2/2). Story: MLR-0128. Gate: `LOCAL_ENTRY` (static configuration and runbook only;
no live monitoring, alerting or provider provisioning).

## 1. Tracked metrics

All metrics are derived from the redacted projection in `MailerTelemetry` (`Mailer.Infrastructure.Observability`)
or from the trusted feedback ledger. The telemetry record type has no field for a body, subject,
recipient address, sender address or OTP, so no such content can enter these metrics.

| Metric | Description | Source | Unit / aggregation |
| --- | --- | --- | --- |
| `mailer.queue.age_seconds` | p95 age of the oldest undispatched outbox entry | `RedactedTelemetryRecord.QueueAgeSeconds` (enqueue-to-observation, clamped at zero) | seconds / p95 |
| `mailer.api.latency_ms` | API request latency | `Mailer.Api` request pipeline (outside MLR-0127) | milliseconds / p95 |
| `mailer.dispatch.attempts_total` | Attempts grouped by typed outcome | `ToRedactedProperties(attempt_number, outcome)` | count / count |
| `mailer.dispatch.unknown_total` | Attempts with `DeliveryEventType.Unknown` | `IsUnknownOutcome` | count / count |
| `mailer.dispatch.suppressed_total` | Attempts carrying a suppression decision | `IsSuppressed` | count / count |
| `mailer.feedback.last_event_age_seconds` | Age of the newest trusted feedback event | `EventLedger` / `StatusProjector` (trusted events only) | seconds / max |
| `mailer.tenant.label` | Bounded tenant label | `BoundTenantLabel` (max 32 chars, `[A-Za-z0-9._-]`, fallback `tenant_other`) | label / latest |

`Unknown` is quarantine, not a failure to retry: an attempt whose outcome is `Unknown` is never
blind-resent or failed over. Queue age is never negative by construction; an unknown attempt is
attempt 0 with `Unknown`.

## 2. Alert rules and responsibility

| Alert | Condition | Severity | Owner | First response |
| --- | --- | --- | --- | --- |
| `MLR-ALERT-QUEUE-AGE` | p95 `mailer.queue.age_seconds` > 300 for 5m | sev2 | `backend-oncall` | Inspect worker lease and outbox relay health; confirm queue depth before treating this as backlog. |
| `MLR-ALERT-UNKNOWN-OUTCOME` | count of `mailer.dispatch.unknown_total` >= 1 in 5m | sev1 | `backend-oncall` | Quarantine the Unknown attempt, preserve the fenced lease, do not blind-resend or fail over; trace the provider accept/reject boundary. |
| `MLR-ALERT-FAILURE-SPIKE` | ratio of `not_accepted_permanent_count` / `attempt_count` > 0.05 over 10m | sev2 | `backend-oncall` | Check suppression, route and sender authorization state; confirm a permanent rejection pattern before any retry. |
| `MLR-ALERT-STALE-EVENTS` | max `mailer.feedback.last_event_age_seconds` > 900 for 5m, only when `accepted_count` > 0 | sev2 | `platform-ops` | Check the feedback consumer and scoped ledger lag; a stale window with no accepted sends is not an alert. |

The alert configuration is static. It names an owner role per rule; it does not page, create a webhook
or execute remediation. Any routing beyond that role is an operational decision outside this story.

## 3. Local synthetic trigger verification

Run from the repository root. The checks are offline and deterministic; they do not contact a provider.

```sh
python -m json.tool services/mailer/infra/monitoring/mailer-alerts.json
```

Then evaluate every rule against its synthetic trigger and its negative case with the inline
validator (see the submission evidence for the exact script and output). Expected results:

- `MLR-ALERT-QUEUE-AGE`: fires at `p95_queue_age_seconds = 360`; does not fire at `120`.
- `MLR-ALERT-UNKNOWN-OUTCOME`: fires at `unknown_count = 1`; does not fire at `0`.
- `MLR-ALERT-FAILURE-SPIKE`: fires at 10/100 = 0.10; does not fire at 4/100 = 0.04.
- `MLR-ALERT-STALE-EVENTS`: fires at age 1200 with `accepted_count = 3`; does not fire at age 1200 with
  `accepted_count = 0` because the `requires` gate fails.

The validator also rejects a document that adds a forbidden content field (`body`, `subject`,
`recipient_email`, `sender_email`, `otp`, `attachments`, `headers`) to any alert input, and it requires
every alert to have a unique id, an existing metric, a valid severity and a non-empty owner role.

Negative cases are intentional: they prove the thresholds and the `requires` gate do not fire on
healthy or idle data. Untested conditions: real queue/feedback windows, real provider accept/reject
timing, and any live alert manager evaluation.

## 4. Redaction and data boundaries

- Forbidden in telemetry, logs and alert inputs: `body`, `subject`, `recipient_email`, `sender_email`,
  `otp`, `attachments`, `headers`.
- Allowed identity fields are limited to `trace_id`, `message_id`, `route_version_id` and `tenant_label`.
- Tenant labels are bounded by `MailerTelemetry.BoundTenantLabel` and fall back to `tenant_other`;
  address-shaped or oversized labels are never forwarded.
- No credentials, real recipients, customer content or tokens are stored in this configuration or runbook.

## 5. Approval constraints and known gaps

- Gate `LOCAL_ENTRY`: local fake/mock only. Real SES access, DNS, controlled sends, app changes and
  external systems require their own approvals and are out of scope.
- Static configuration only: no alert manager, webhook or remediation action is wired.
- Known gaps: thresholds are local starting values, not production SLOs; no live ingestion or
  evaluation is proven; `mailer.api.latency_ms` and `mailer.feedback.last_event_age_seconds`
  producers live outside this story and must be wired before a real deployment.