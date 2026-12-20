# Transport boundary design (contract proposal; not compiled)

## Invariants
Application and Domain own stable logical ids, tenant/stream, message versions, content references, suppression, quotas, routing policy, attempts and event facts. Ports expose only neutral types. Provider-specific packages, resource IDs, SDK results, status codes, signing, API credentials and config belong to adapter projects/composition root. Worker orchestrates, adapter submits **one** recipient. Raw public MIME is out of scope; create safe MIME inside core from approved templates, do not trust arbitrary headers.

## Proposed C# signatures (illustrative)
```csharp
public interface IEmailTransport {
    Task<SubmissionResult> SubmitAsync(TransportSubmission request,
        CancellationToken ct);
}
public interface ITransportCapabilities {
    TransportCapabilities Describe(RouteBinding binding);
}
public interface ITransportEventNormalizer {
    IReadOnlyList<TransportFact> Normalize(VerifiedTransportEvent input);
}
public interface ITransportReconciler {
    Task<ReconcileResult> ReconcileAsync(AttemptRef attempt,
        CancellationToken ct);
}
public interface IDispatchQueue {
    Task PublishAsync(DispatchRef item, CancellationToken ct);
    // Consumer lease/ack adapter; at-least-once, never exactly-once.
}
public interface ISecretResolver { /* infrastructure-only secret ref lookup */ }
```
- TransportSubmission: AttemptId, RecipientId, MessageId, TenantId, RouteVersionId, logical SenderIdentityId, one recipient address, rendered immutable content ref/hash, MIME bytes/stream (bounded), expiry, metadata whitelisted. Adapter internally resolves verified envelope return path and credential. IDs are opaque, not email addresses.
- SubmissionResult: Kind = AcceptedByTransport | NotAcceptedTransient | NotAcceptedPermanent | PolicyBlocked | Unknown. Include TransportInstanceId, optional receipt id / queue id, provider diagnostic classification (redacted), phase evidence, optional retry-after. No generic bool Success, untyped string error, SDK type or synchronous claim of inbox delivery. A send cancellation/timeout after potential handoff is Unknown; adapter must disable automatic retries for possibly accepted submit calls.
- VerifiedTransportEvent is created by ingress authenticator ONLY; trusted source account, route instance, timestamp, dedupe basis and bounded raw event. TransportFact contains internal correlation (or unmatched quarantine), normalized event kind, observation/occurrence time, receipt namespace, evidence and redacted diagnostic. Correlation by trusted adapter mapping + internal tag/attempt, never untrusted tenant sent by webhook.
- ReconcileResult: FoundAccepted, FoundRemoteOutcome, ProvenNotAccepted, Inconclusive, NotSupported. Only ProvenNotAccepted can unlock an ambiguous attempt for explicit policy authorization. Provider absence or no lookup is not proof.
- TransportCapabilities: supported MIME size, address syntax/UTF8, per-sender identity/signing, feedback event coverage, query/cancel support, retry/expiry controls, attachment support and routing health. Unknown/unsupported are explicit; route configuration and runtime checks cannot assume features. For security mail, short TTL before dispatch is not a guarantee of downstream arrival/cancel.
- Route binding: immutable RouteVersionId, logical tenant/stream and sender identity, TransportKey/InstanceId, credential reference, adapter-specific config reference, limits and verified state. No provider selection from customer SDK. Registry resolves adapter once per attempt; secrets never in route payload or logs.

## Retry / state ownership
Core commits message/recipient/outbox before HTTP 202. Queue is at-least-once. Atomically claim recipient, persist attempt/route version before network call. If confirmed preacceptance transient, retry under caps/expiry; if accepted, transport now owns delivery retries (SES, Postal, Postfix, Haraka, proprietary spool). SMTP final 250 is responsibility transfer to that peer, not inbox. A remote final 250 is mail-server acceptance only. If crash/timeout between network accept and durable receipt, quarantine Unknown, hold; events can resolve later. Do not resend accepted/unknown after route change. SMTP DSNs and feedback may be absent or forged; verify/correlate and retain uncertainty. Late bounce/complaint updates suppression without erasing earlier fact.

## Configuration example
```json
{
  "activeRouteVersion": "vision-tx-r1",
  "routes": [
    {"version":"vision-tx-r1","tenant":"vision","stream":"transactional","transport":"ses-v2","instance":"ses-account-region-1","identity":"vision-tx","optionsRef":"ses/vision","secretRef":"workload-role","enabled":true},
    {"version":"vision-tx-r2","tenant":"vision","stream":"transactional","transport":"postal-api","instance":"postal-lab-1","identity":"vision-tx","optionsRef":"postal/vision","secretRef":"vault/postal-vision","enabled":false}
  ]
}
```
This is illustrative and not a real domain, account, credential, or deploy config. Switch only after second route verification/authorization, not by editing env blindly. Revalidate DNS, IP reputation, consent, quotas and receiving mail headers. Pause route, drain accepted attempts, persist version, atomically set future eligible new/never-handed-off attempts. Keep old callback credentials until agreed evidence retention window. Failback future unsent only; unknown stays quarantined. Canary routing uses deterministic cohort/exclusive choice at recipient acceptance, not simultaneous sending.

## V3 operational refinements
The transport boundary is unchanged. A worker stores a fenced attempt and immutable route prior to handoff; final admission linearizes pause, suppression, expiry and quota checks before invoking transport. Do not hold a database transaction over a network call. Pause or complaint after an already-admitted attempt can prevent subsequent admission, not guarantee cancellation of the accepted/in-flight message. A stale worker must not create a new handoff; ambiguous loss of an admitted attempt becomes Unknown. Explicit preacceptance evidence is needed before retry. In LOCAL/TEST, only fake, injected SES mock and private fixture SMTP are permitted; real provider client construction/dispatch fails closed. Platform egress enforcement and test fixtures supplement startup checks. Production identity, provider access, real seed and cutover are separately approved.
