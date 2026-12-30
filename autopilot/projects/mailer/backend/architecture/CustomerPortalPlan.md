# Customer portal read model

MLR-0204 defines the Angular-facing navigation and HTTP contract for the local portal slice. Implementation starts with MLR-0205, whose host switch defaults to off. The Angular shell and its browser checks follow in MLR-0206–0208 after frontend registration. Public access and live provider controls have their own approval.

## Session and project scope

Angular uses a same-origin server-side session. Mailer credentials and provider keys stay on the server. Resolve the current customer, active project membership and selected project from authenticated server state on every request. A UI route, browser header or query filter cannot grant permission. Resolve the stream from an authorized selection for routes that require one. Clear cached results and continuation cursors after a project or stream change.

| View | Required grant | Scope |
| --- | --- | --- |
| Domain status, usage and a suppression detail | Active project Owner, Admin, Developer or Viewer with a grant for the selected stream | Tenant, application and stream |
| Delivery log | Active approved project member with full project log-read access | Tenant and application |
| Support case detail | Separate operator identity and active, case-bound authorization for the same project | Exact case, tenant and application |

The current event reader and message status reader scope reads by tenant and application. A stream-only grant cannot use the app-wide delivery log. A full project grant may optionally narrow the view after domain-level permissions are enforced. Customer roles never grant the support route. Operator status alone cannot grant a case or broaden its scope. Missing membership or audit dependencies fail closed.

## Views and response contracts

All reads are under `/v1/portal`. Use dedicated response projections and allowlisted properties. Responses with customer context carry `Cache-Control: no-store`. Navigation in the Angular shell mirrors the rows below.

| Navigation | Read | Allowed response and behavior |
| --- | --- | --- |
| Domains | `GET /domains/{id}` | Challenge ID, domain, verification status, most recent check, verification time, drift and route-disabled flags. Relies on the scoped domain read port. The portal excludes verification tokens, raw DNS record values and unfiltered failure diagnostics. |
| Delivery log | `GET /events` with optional `messageId`, `cursor` and `limit` | Opaque message and event IDs, normalized event type and timestamps. Use the existing tenant/app event read port. Exclude addresses, provider IDs, credentials, content and provider payloads. Render remote acceptance as reported by the transport. |
| Usage | `GET /usage` with optional `from`, `to`, `cursor` and `limit` | Scope-bound UTC daily counters, totals and coverage or reconciliation state supported by the usage reader. Recipient-based counts do not represent billed units. Show an explicit empty state for an empty result. Omit provider price, refund details and invoice mutation. |
| Suppressions | `GET /suppressions` and `GET /suppressions/{id}` | Opaque record ID, reason, time and masked recipient in the selected scope. Search accepts `reason` (`complaint` or `invalid_recipient`), `limit` (default 25, maximum 100) and a protected `cursor`. The response contains `items`, `hasMore` and `nextCursor`, ordered by creation time and ID. Global inventory, recipient filters, exports and complaint overrides are excluded. |
| Support | `GET /support/cases/{id}` | Case ID, coarse case state and an authorized masked diagnosis category. A server-side resolver checks the assignment and current scope. Record authorized access under the case and actor identity before returning the projection. Exclude email addresses, message content, provider diagnostics and free-form notes. |

Use the existing event and usage cursor validators and bounded page sizes. A continuation never replaces the access check. Use inclusive start and exclusive end for usage periods. The UI sends an explicit UTC window, with the last seven complete UTC days as its initial view. The backend validates the window and always constrains the reader to the server grant. Reads by ID return the same `404` for an absent and a foreign ID. Use `401` for a missing session, `403` for a role without the requested capability, `400` for invalid filters and `503` when a required reader or audit facility is unavailable. Lists return `200` with empty items when an authorized query finds no results.

## Support and abuse workflows

A customer can report an issue using the opaque message or suppression ID displayed in the portal. Case creation and assignment belong to the support workflow. The read slice only handles a separately authorized support case. Present denied, unavailable and empty states separately. Never allow a requester to probe if another project's case exists. Support access logging records who accessed the case, the authorized project, the case ID and time. Keep evidence redacted.

Complaint or permanent-bounce state is an observation. The portal does not write suppression records, clear complaints, resend unknown delivery attempts, rotate keys, trigger webhooks or issue refunds. The existing operational commands, webhook retry and billing flows retain their own permissions and audit history.

## Implementation and verification

- Use the committed [developer quickstart](../docs/PublicDeveloperQuickstart.md) for intake, credential handling and the status scope boundary. The new portal is a distinct session-authorized API and does not weaken existing v1 endpoints.
- Reuse the named domain, event, usage and suppression read ports. The support seam must check a specific current assignment, enforce the exact project and audit access. Leave the portal disabled by default. An enabled local fixture supplies approved reader and authorization implementations. Missing implementations must refuse access.
- Verify each data projection and the default-off host route in MLR-0205. Cover invalid filters, authorized empty data, absent versus foreign IDs, disabled or stale grants, support/customer isolation, missing readers or audit, fixed scoping, omitted secrets and no writes. Exercise cursor reuse after an unauthorized scope change.
- The MLR-0201 receipt at `45564cf0c132bdec07d3cff36cf0275645037909` covers tenant-scoped webhook retries and replay limits. The MLR-0203 receipt at `8d31e3920bb915db8c555d0dbbd87a1dcf2df0c4` covers immutable usage reconciliation and audited refunds. These are source constraints for the portal contract. This story changes the design document only.
