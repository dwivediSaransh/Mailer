# Mailer HTTP v1 developer quickstart

Use this guide with Mailer's local fixture host and fake delivery. You need an approved fixture sender ID, a published fixture template version and a server-side key for the same tenant, application and stream. The examples use a synthetic recipient and the fixture `welcome` template version 1. They assume the host is listening on a numeric loopback address. The default standalone API fails closed until its intake and status stores are configured.

## Submit and confirm a message

Set `MAILER_BASE_URL`, `MAILER_API_KEY` and `MAILER_SENDER_ID` from the fixture host. Run the HTTP example with PowerShell 7. Set `MAILER_EVENT_ID` to the stable ID of one test event. Keep the API key on the server. Mailer derives tenant, application and stream from the key in `X-Api-Key`.

~~~powershell
$origin = [uri]$env:MAILER_BASE_URL
if (-not $origin.IsAbsoluteUri -or $origin.Scheme -ne 'http' -or $origin.Host -ne '127.0.0.1') {
    throw 'Use the local Mailer fixture origin over numeric loopback.'
}
$headers = @{
    'X-Api-Key' = $env:MAILER_API_KEY
    'Idempotency-Key' = $env:MAILER_EVENT_ID
}
$body = @{
    senderIdentityId = $env:MAILER_SENDER_ID
    recipients = @(@{ address = 'ada@example.invalid' })
    templateId = 'welcome'
    templateVersion = 1
    variables = @{ name = 'Ada' }
} | ConvertTo-Json -Depth 5 -Compress

$accept = Invoke-WebRequest -Uri ([uri]::new($origin, '/v1/messages')) -Method Post -Headers $headers -ContentType 'application/json' -Body $body
if ($accept.StatusCode -ne 202) { throw 'Mailer did not acknowledge durable intake.' }
$message = $accept.Content | ConvertFrom-Json

$replay = Invoke-RestMethod -Uri ([uri]::new($origin, '/v1/messages')) -Method Post -Headers $headers -ContentType 'application/json' -Body $body
if ($replay.messageId -ne $message.messageId) { throw 'The replay returned a different message.' }

$readHeaders = @{ 'X-Api-Key' = $env:MAILER_API_KEY }
$status = Invoke-RestMethod -Uri ([uri]::new($origin, "/v1/messages/$($message.messageId)")) -Headers $readHeaders
$status.recipients
~~~

A `202` acknowledges committed intake and returns `messageId`, `status`, `recipientIds` and `acceptedAt`. The status route returns per-recipient facts scoped to the key's tenant and application. Stream is part of the intake grant. The current status lookup does not independently filter by stream within the application. Acceptance and delivery are separate. A simulation may produce local facts without contacting a provider.

## Use the typed .NET client

Reference [Mailer.Clients.DotNet](../../../../../services/mailer/src/Mailer.Clients.DotNet/Mailer.Clients.DotNet.csproj). The server injects the origin and scoped key. The DTO carries the same body as the HTTP example.

~~~csharp
using Mailer.Clients.DotNet;
using Mailer.Contracts;

using var client = new MailerClient(
    Environment.GetEnvironmentVariable("MAILER_BASE_URL") ?? throw new InvalidOperationException("Mailer origin is required."),
    Environment.GetEnvironmentVariable("MAILER_API_KEY") ?? throw new InvalidOperationException("Mailer fixture key is required."));

var intake = new MessageIntakeDto
{
    SenderIdentityId = Environment.GetEnvironmentVariable("MAILER_SENDER_ID") ?? throw new InvalidOperationException("Fixture sender is required."),
    Recipients = [new MessageRecipientDto { Address = "ada@example.invalid" }],
    TemplateId = "welcome",
    TemplateVersion = 1,
    Variables = new Dictionary<string, string> { ["name"] = "Ada" }
};
var eventId = Environment.GetEnvironmentVariable("MAILER_EVENT_ID") ?? throw new InvalidOperationException("Stable event ID is required.");
var accepted = await client.SubmitAsync(intake, eventId);
var status = await client.GetStatusAsync(Guid.Parse(accepted.MessageId));
~~~

For a durable source application, use the [transactional outbox sample](../../../../../services/mailer/samples/dotnet/SourceOutbox.md). Both samples assume a configured local host. Use the same immutable request and key while reconciling an uncertain submission. The intake route retains keys for a bounded window. After that window use the stored message ID or reconcile the original event before issuing any new submission.

## Handle failures

| Result | Action |
| --- | --- |
| `400` or `413` | Fix the request, template input or size before attempting a new submission. |
| `401` | Check the server credential and whether it was rotated or revoked. |
| `403` | Check that the sender and operation are permitted for that credential's scope. |
| `404` on status | Check the message ID and owning scope. Foreign and missing messages have the same response. |
| `409` | The key is already bound to another payload. Reconcile the original event and its stable payload. |
| `422` | Check that the requested template version exists, is published and renders with the supplied variables. |
| `429` | Honor `Retry-After` when present. Retain the same key and payload. |
| `503` or request timeout | Apply bounded backoff and retry the same key and payload within the supported retry window. Preserve uncertain attempts for reconciliation. |

The HTTP surface uses problem responses. The typed client raises `MailerClientException` for unsuccessful requests. Log the problem type, safe status and an opaque event ID. Keep keys, request bodies and recipient details out of logs.

## Move an application to the v1 contract

1. Map one transactional app event to an approved sender identity, immutable template version, and the template's named variables. Keep the app's original event ID and exact mapped request together in its durable outbox.
2. Resolve the tenant, app and stream key in the server. Compare first intake, same-event replay, modified-request conflict and per-recipient status in the isolated fixture.
3. Keep credential administration on the separate developer session. The fixture exercises `POST /v1/developer-keys`, `POST /v1/developer-keys/{id}/rotate` and `DELETE /v1/developer-keys/{id}`. Store the once-revealed key in server configuration. Verify the old key loses access at rotation and the replacement loses access at revocation. A send key cannot manage credentials.
4. Keep the sample in fake-events mode with synthetic addresses. An actual trial needs an approved key purpose, project, recipient allowlist, expiry and reserved quota. This contract has no raw MIME, vendor route selection or inbox-delivery guarantee.

## Verification

The HTTP and SDK examples use the request fields, authentication headers, replay behavior and result types exercised by `MessageIntakeEndpointTests`, `StatusEndpointTests` and `DotNetClientTests`. The first two use the isolated PostgreSQL fixture. The SDK suite tests its request and response handling with a local HTTP stub. `DeveloperKeyEndpointTests` verifies key lifecycle and access boundaries. `SandboxPolicyTests` verifies the local simulation and trial controls.

The extracted PowerShell and .NET examples also ran against one Kestrel loopback host and one disposable PostgreSQL database. Intake returned 202 on the first submission and replay. The status reads returned 200 for the same message ID. The database held one message and one outbox row after both examples. The focused contract run passed 44 out of 44 tests under .NET 11.0.101.
