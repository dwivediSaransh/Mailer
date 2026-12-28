# .NET source-outbox sample

`SourceOutboxSample.cs` demonstrates how a server-side outbox worker submits messages through
the typed `.NET` client (`Mailer.Clients.DotNet.MailerClient`) with deterministic idempotency
keys and safe retry handling.

## Key behaviors

- **Stable key from immutable identity**: `SourceOutboxDispatcher.DeriveIdempotencyKey` hashes
  the length-prefixed `(SourceSystem, EventType, EventId)` tuple with SHA-256 (`outbox-v1-...`).
  Retries for the same source event always reuse the exact same `Idempotency-Key`, while
  distinct events always produce distinct keys.
- **In-call variable snapshot**: `SourceOutboxDispatcher.DispatchAsync` snapshots
  `SourceOutboxEvent.Variables` once at dispatch entry so caller mutations between retry
  attempts cannot alter the serialized payload for the same `Idempotency-Key`. Note that this
  in-call snapshot only protects in-flight retries and does not provide persistent outbox storage
  across process restarts.
- **Retry only on ambiguous outcomes**: Client-side timeouts (`MailerClientException.IsTimeout`),
  transient transport errors (`HttpRequestException`), and 502/503/504 responses have an unknown
  outcome and retry with the same `Idempotency-Key`. Definitive rejections (such as 401 or 409)
  and caller cancellations fail immediately without retrying.
- **Server-injected credentials**: `SourceOutboxDispatcher` requires a server-injected
  `MailerClientOptions` (`BaseUrl` and `ApiKey`). Credentials are never hardcoded, defaulted, or
  passed in query parameters. Tests inject a fake `HttpMessageHandler` via
  `MailerClientOptions.Handler`.

## Verification

Run the focused sample tests and full solution build from `services/mailer`:

```powershell
dotnet test tests/Mailer.Tests/Mailer.Tests.csproj --filter FullyQualifiedName~SourceOutboxSampleTests
dotnet build Mailer.sln
```

This sample uses synthetic `.invalid` recipient addresses and an injected fake HTTP handler. No
real SES, DNS, live email, or external service is used.
