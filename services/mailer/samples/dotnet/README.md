# .NET client sample

This folder documents the minimal composition sample for the typed .NET client in
`src/Mailer.Clients.DotNet`. The client is transport-only: it calls the Mailer HTTP v1 API and
never contacts a provider, holds a provider credential, or logs a key, body or response.

## Server-injected credentials

The API key is a server-scoped credential supplied by the host at composition time. Bind it
from configuration, user secrets or a secret store; never hardcode it and never put it in a
query string. The library has no default key and no environment lookup.

```csharp
var configuration = builder.Configuration;

var options = new MailerClientOptions
{
    BaseUrl = configuration["Mailer:BaseUrl"] ?? throw new InvalidOperationException("Mailer:BaseUrl is required."),
    ApiKey = configuration["Mailer:ApiKey"] ?? throw new InvalidOperationException("Mailer:ApiKey is required."),
    Timeout = TimeSpan.FromSeconds(10),
};

services.AddSingleton(options);
services.AddTransient<MailerClient>(serviceProvider =>
    MailerClientExtensions.Create(serviceProvider.GetRequiredService<MailerClientOptions>()));
```

Resolve the client from DI for the lifetime of the operation that uses it. The client owns its
`HttpClient`; disposing the resolved instance disposes that client and its handler, while a
caller-supplied handler is left alone.

## Bounded timeout and cancellation

The default timeout is 30 seconds. Set `MailerClientOptions.Timeout` for a shorter bounded
timeout. A client-side timeout means the outcome is unknown, so retry with the **same**
`Idempotency-Key`; the server replays the original acknowledgment instead of creating a
second message. Pass a `CancellationToken` for caller-initiated shutdown; cancellation is
propagated to the request and is not retried automatically.

```csharp
using MailerClient client = serviceProvider.GetRequiredService<MailerClient>();

using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
try
{
    MessageAcceptedDto accepted = await client.SubmitAsync(intake, "idempotency-key-1", cancellation.Token);
    MessageStatusResponse status = await client.GetStatusAsync(Guid.Parse(accepted.MessageId), cancellation.Token);
}
catch (MailerClientException exception) when (exception.IsTimeout)
{
    // Unknown outcome: retry the same submission with the same Idempotency-Key.
}
```

## Negative and boundary behavior

- A null, empty or whitespace base URL or API key throws `ArgumentException` before a client is
  created; DI resolution with a blank key fails instead of falling back to a default.
- A non-success API response raises `MailerClientException` with the status, problem type and
  detail; the exception never contains the key, body or provider values.
- An empty idempotency key is rejected before the request is sent.
- The client assembly does not embed an API key; the key only comes from the injected options.

The sample uses `.invalid` addresses and local fakes. Real SES, DNS, live sends and delivery are
outside this sample and require their own approvals.