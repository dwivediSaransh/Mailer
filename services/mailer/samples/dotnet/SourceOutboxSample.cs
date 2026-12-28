using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Clients.DotNet;
using Mailer.Contracts;

namespace Mailer.Samples.DotNet;

/// <summary>
/// Immutable source-system outbox event. The tuple (<see cref="SourceSystem"/>,
/// <see cref="EventType"/>, <see cref="EventId"/>) uniquely identifies the event across retries.
/// </summary>
public sealed record SourceOutboxEvent(
    string SourceSystem,
    string EventType,
    string EventId,
    string SenderIdentityId,
    string RecipientAddress,
    string TemplateId,
    int TemplateVersion,
    IReadOnlyDictionary<string, string>? Variables = null,
    string? CorrelationId = null);

/// <summary>
/// Result of dispatching one <see cref="SourceOutboxEvent"/> through <see cref="MailerClient"/>.
/// </summary>
public sealed record OutboxDispatchResult(
    MessageAcceptedDto Accepted,
    string IdempotencyKey,
    int Attempts);

/// <summary>
/// Server-side outbox dispatcher sample using the typed <see cref="MailerClient"/>.
/// Credentials are always server-injected through <see cref="MailerClientOptions"/>, and
/// idempotency keys are deterministically derived from immutable source-event identity.
/// </summary>
public sealed class SourceOutboxDispatcher
{
    private readonly MailerClientOptions _options;

    public SourceOutboxDispatcher(MailerClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            throw new ArgumentException("A base URL is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("An API key is required.", nameof(options));
        }

        _options = options;
    }

    /// <summary>
    /// Derives a stable, collision-resistant idempotency key from immutable source-event identity.
    /// Length-prefixed encoding prevents boundary collisions across segments.
    /// </summary>
    public static string DeriveIdempotencyKey(SourceOutboxEvent sourceEvent)
    {
        ArgumentNullException.ThrowIfNull(sourceEvent);
        if (string.IsNullOrWhiteSpace(sourceEvent.SourceSystem))
        {
            throw new ArgumentException("SourceSystem is required.", nameof(sourceEvent));
        }

        if (string.IsNullOrWhiteSpace(sourceEvent.EventType))
        {
            throw new ArgumentException("EventType is required.", nameof(sourceEvent));
        }

        if (string.IsNullOrWhiteSpace(sourceEvent.EventId))
        {
            throw new ArgumentException("EventId is required.", nameof(sourceEvent));
        }

        string canonical = string.Create(
            null,
            $"{sourceEvent.SourceSystem.Length}:{sourceEvent.SourceSystem}|{sourceEvent.EventType.Length}:{sourceEvent.EventType}|{sourceEvent.EventId.Length}:{sourceEvent.EventId}");
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return $"outbox-v1-{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    /// <summary>
    /// Submits <paramref name="sourceEvent"/> using a single stable <c>Idempotency-Key</c>.
    /// Snapshots <see cref="SourceOutboxEvent.Variables"/> once at dispatch entry so caller
    /// mutations between attempts cannot alter the serialized payload. This in-call snapshot does
    /// not provide persistent outbox storage across process restarts.
    /// Retries only when the outcome is ambiguous (client timeout or 502/503/504); definitive
    /// rejections (such as 401 or 409) and caller cancellations fail immediately.
    /// </summary>
    public async Task<OutboxDispatchResult> DispatchAsync(
        SourceOutboxEvent sourceEvent,
        int maxAttempts = 3,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceEvent);
        if (maxAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), "At least one attempt is required.");
        }

        string idempotencyKey = DeriveIdempotencyKey(sourceEvent);
        IReadOnlyDictionary<string, string> variablesSnapshot = sourceEvent.Variables is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(sourceEvent.Variables, StringComparer.Ordinal);
        var intake = new MessageIntakeDto
        {
            SenderIdentityId = sourceEvent.SenderIdentityId,
            Recipients = new List<MessageRecipientDto>
            {
                new() { Address = sourceEvent.RecipientAddress },
            },
            TemplateId = sourceEvent.TemplateId,
            TemplateVersion = sourceEvent.TemplateVersion,
            Variables = variablesSnapshot,
            CorrelationId = sourceEvent.CorrelationId,
        };

        using MailerClient client = MailerClientExtensions.Create(_options);

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                MessageAcceptedDto accepted = await client
                    .SubmitAsync(intake, idempotencyKey, cancellationToken)
                    .ConfigureAwait(false);
                return new OutboxDispatchResult(accepted, idempotencyKey, attempt);
            }
            catch (MailerClientException ex) when (attempt < maxAttempts && IsAmbiguousOutcome(ex))
            {
                // Outcome is unknown (timeout or transient gateway/service-unavailable); retry with
                // the exact same Idempotency-Key so the server replays instead of duplicating.
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                // Transport failure before receiving a definitive HTTP response: retry with same key.
            }
        }

        throw new InvalidOperationException("Unreachable retry loop termination.");
    }

    private static bool IsAmbiguousOutcome(MailerClientException exception) =>
        exception.IsTimeout ||
        exception.StatusCode is HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;
}
