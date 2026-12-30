using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Mailer.Application.Webhooks;

/// <summary>
/// Deterministic, idempotent delivery identifier derived from tenant, endpoint, and event identity
/// so repeated scheduling of the same logical delivery always maps to the same delivery ID.
/// </summary>
public static class WebhookDeliveryId
{
    public static Guid Create(string tenantId, string endpointId, string eventId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("Tenant ID is required.", nameof(tenantId));
        }

        if (string.IsNullOrWhiteSpace(endpointId))
        {
            throw new ArgumentException("Endpoint ID is required.", nameof(endpointId));
        }

        if (string.IsNullOrWhiteSpace(eventId))
        {
            throw new ArgumentException("Event ID is required.", nameof(eventId));
        }

        string canonical = string.Concat(
            tenantId.Trim(),
            "\n",
            endpointId.Trim(),
            "\n",
            eventId.Trim());

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(canonical), hash);
        Span<byte> uuidBytes = stackalloc byte[16];
        hash[..16].CopyTo(uuidBytes);

        // Stamp RFC 4122 version 5 / variant bits for a stable deterministic UUID.
        uuidBytes[6] = (byte)((uuidBytes[6] & 0x0F) | 0x50);
        uuidBytes[8] = (byte)((uuidBytes[8] & 0x3F) | 0x80);

        return new Guid(uuidBytes);
    }
}

/// <summary>
/// Provider-neutral outcome of one outbound webhook delivery attempt.
/// </summary>
public enum WebhookDeliveryAttemptOutcome
{
    Delivered = 0,
    TransientFailure = 1,
    PermanentFailure = 2,
    SsrfBlocked = 3
}

/// <summary>
/// Bounded dead-letter reason codes for failed or blocked webhook deliveries.
/// </summary>
public enum WebhookDeadLetterReason
{
    RetryBudgetExhausted = 0,
    DeliveryWindowExpired = 1,
    PermanentRejection = 2,
    SsrfBlocked = 3
}

/// <summary>
/// Disposition produced by <see cref="WebhookDeliveryPolicy.EvaluateAttempt"/>.
/// </summary>
public enum WebhookDeliveryDisposition
{
    Delivered = 0,
    RetryScheduled = 1,
    DeadLettered = 2
}

/// <summary>
/// Bounded retry and replay-window configuration for outbound webhook delivery.
/// </summary>
public sealed class WebhookRetryOptions
{
    public static WebhookRetryOptions Default { get; } = new(
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(15),
        5,
        0.25,
        TimeSpan.FromHours(24));

    public WebhookRetryOptions(
        TimeSpan baseDelay,
        TimeSpan maxDelay,
        int maxAttempts,
        double jitterFraction,
        TimeSpan replayWindow)
    {
        if (baseDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(baseDelay), "Base delay must be positive.");
        }

        if (maxDelay < baseDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDelay), "Max delay must be at least base delay.");
        }

        if (maxAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), "Max attempts must be at least one.");
        }

        if (jitterFraction is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(jitterFraction), "Jitter fraction must be between 0 and 1.");
        }

        if (replayWindow <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(replayWindow), "Replay window must be positive.");
        }

        BaseDelay = baseDelay;
        MaxDelay = maxDelay;
        MaxAttempts = maxAttempts;
        JitterFraction = jitterFraction;
        ReplayWindow = replayWindow;
    }

    public TimeSpan BaseDelay { get; }

    public TimeSpan MaxDelay { get; }

    public int MaxAttempts { get; }

    public double JitterFraction { get; }

    public TimeSpan ReplayWindow { get; }
}

/// <summary>
/// Inputs required to evaluate a webhook delivery attempt against retry/DLQ caps.
/// </summary>
public sealed record WebhookDeliveryAttemptInput(
    WebhookDeliveryAttemptOutcome Outcome,
    int AttemptNumber,
    DateTimeOffset AttemptAt,
    DateTimeOffset DeliveryExpiresAt,
    string? Diagnostic = null);

/// <summary>
/// Deterministic decision for a webhook delivery attempt.
/// </summary>
public sealed record WebhookDeliveryDecision(
    WebhookDeliveryDisposition Disposition,
    int AttemptNumber,
    DateTimeOffset? NextAttemptAt,
    TimeSpan? Delay,
    WebhookDeadLetterReason? DeadLetterReason,
    DateTimeOffset? ReplayExpiresAt,
    string Reason)
{
    public bool IsRetry => Disposition == WebhookDeliveryDisposition.RetryScheduled;

    public bool IsDeadLettered => Disposition == WebhookDeliveryDisposition.DeadLettered;
}

/// <summary>
/// Explicit operator/system replay request requiring actor attribution and reason for auditability.
/// </summary>
public sealed record WebhookReplayRequest(
    bool ReplayAuthorized,
    string Actor,
    string Reason);

/// <summary>
/// Outcome of evaluating a webhook dead-letter replay request.
/// </summary>
public sealed record WebhookReplayDecision(
    bool IsAllowed,
    string Reason,
    DateTimeOffset? ReplayExpiresAt);

/// <summary>
/// Pure application policy governing idempotent webhook delivery, capped exponential backoff
/// retries, dead-lettering, audited replay eligibility, and SSRF destination pre-checks.
/// </summary>
public static class WebhookDeliveryPolicy
{
    public const int MaxActorLength = 255;
    public const int MaxReasonLength = 512;

    public static WebhookDeliveryAttemptOutcome ClassifyHttpStatus(int statusCode)
    {
        if (statusCode is >= 200 and < 300)
        {
            return WebhookDeliveryAttemptOutcome.Delivered;
        }

        if (statusCode is 408 or 429 or >= 500)
        {
            return WebhookDeliveryAttemptOutcome.TransientFailure;
        }

        if (statusCode is >= 400 and < 500)
        {
            return WebhookDeliveryAttemptOutcome.PermanentFailure;
        }

        return WebhookDeliveryAttemptOutcome.TransientFailure;
    }

    /// <summary>
    /// Validates a webhook destination URI at the application boundary before scheduling or replay
    /// to reject insecure schemes, embedded credentials, fragments, IP literals, and unlisted hosts/ports.
    /// </summary>
    public static bool TryValidateDestinationUri(
        Uri? destinationUri,
        IReadOnlySet<string> allowedHosts,
        IReadOnlySet<int>? allowedPorts,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(allowedHosts);

        if (destinationUri is null || !destinationUri.IsAbsoluteUri)
        {
            error = "Webhook destination must be an absolute URI.";
            return false;
        }

        if (!string.Equals(destinationUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Webhook destination must use HTTPS.";
            return false;
        }

        if (!string.IsNullOrEmpty(destinationUri.UserInfo))
        {
            error = "Webhook destination cannot contain userinfo credentials.";
            return false;
        }

        if (!string.IsNullOrEmpty(destinationUri.Fragment))
        {
            error = "Webhook destination cannot contain a URI fragment.";
            return false;
        }

        string normalizedHost = NormalizeHost(destinationUri.IdnHost);
        if (string.IsNullOrEmpty(normalizedHost))
        {
            error = "Webhook destination host is required.";
            return false;
        }

        if (IPAddress.TryParse(normalizedHost, out _))
        {
            error = "Webhook destination cannot be a raw IP literal.";
            return false;
        }

        if (!allowedHosts.Contains(normalizedHost))
        {
            error = $"Webhook destination host '{normalizedHost}' is not in the allowlist.";
            return false;
        }

        int port = destinationUri.IsDefaultPort ? 443 : destinationUri.Port;
        if (allowedPorts is null)
        {
            if (port != 443)
            {
                error = $"Webhook destination port {port} is not allowed.";
                return false;
            }
        }
        else if (!allowedPorts.Contains(port))
        {
            error = $"Webhook destination port {port} is not allowed.";
            return false;
        }

        error = null;
        return true;
    }

    public static WebhookDeliveryDecision EvaluateAttempt(
        WebhookDeliveryAttemptInput input,
        Random random,
        WebhookRetryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(random);

        options ??= WebhookRetryOptions.Default;

        if (input.AttemptNumber < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "Attempt number must be at least 1.");
        }

        if (input.Outcome == WebhookDeliveryAttemptOutcome.Delivered)
        {
            return new WebhookDeliveryDecision(
                WebhookDeliveryDisposition.Delivered,
                input.AttemptNumber,
                null,
                null,
                null,
                null,
                "Webhook delivery succeeded.");
        }

        if (input.Outcome == WebhookDeliveryAttemptOutcome.SsrfBlocked)
        {
            return new WebhookDeliveryDecision(
                WebhookDeliveryDisposition.DeadLettered,
                input.AttemptNumber,
                null,
                null,
                WebhookDeadLetterReason.SsrfBlocked,
                null,
                string.IsNullOrWhiteSpace(input.Diagnostic)
                    ? "Webhook dispatch was blocked by SSRF policy."
                    : input.Diagnostic);
        }

        if (input.Outcome == WebhookDeliveryAttemptOutcome.PermanentFailure)
        {
            return new WebhookDeliveryDecision(
                WebhookDeliveryDisposition.DeadLettered,
                input.AttemptNumber,
                null,
                null,
                WebhookDeadLetterReason.PermanentRejection,
                null,
                string.IsNullOrWhiteSpace(input.Diagnostic)
                    ? "Webhook destination permanently rejected the delivery."
                    : input.Diagnostic);
        }

        if (input.AttemptNumber >= options.MaxAttempts)
        {
            return new WebhookDeliveryDecision(
                WebhookDeliveryDisposition.DeadLettered,
                input.AttemptNumber,
                null,
                null,
                WebhookDeadLetterReason.RetryBudgetExhausted,
                input.AttemptAt + options.ReplayWindow,
                $"Retry budget exhausted after {input.AttemptNumber} attempt(s).");
        }

        TimeSpan baseBackoff = ComputeExponentialDelay(options.BaseDelay, options.MaxDelay, input.AttemptNumber);
        double jitterFactor = 1.0 + (random.NextDouble() * options.JitterFraction);
        TimeSpan delay = TimeSpan.FromTicks((long)Math.Round(baseBackoff.Ticks * jitterFactor));
        DateTimeOffset nextAttemptAt = input.AttemptAt + delay;

        if (nextAttemptAt > input.DeliveryExpiresAt)
        {
            return new WebhookDeliveryDecision(
                WebhookDeliveryDisposition.DeadLettered,
                input.AttemptNumber,
                null,
                null,
                WebhookDeadLetterReason.DeliveryWindowExpired,
                input.AttemptAt + options.ReplayWindow,
                $"Next retry at {nextAttemptAt:O} exceeds delivery window expiry {input.DeliveryExpiresAt:O}.");
        }

        return new WebhookDeliveryDecision(
            WebhookDeliveryDisposition.RetryScheduled,
            input.AttemptNumber + 1,
            nextAttemptAt,
            delay,
            null,
            null,
            string.IsNullOrWhiteSpace(input.Diagnostic)
                ? $"Scheduled retry attempt {input.AttemptNumber + 1} at {nextAttemptAt:O}."
                : input.Diagnostic);
    }

    public static WebhookReplayDecision EvaluateReplay(
        WebhookDeadLetterReason deadLetterReason,
        DateTimeOffset deadLetteredAt,
        DateTimeOffset? replayExpiresAt,
        WebhookReplayRequest request,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Actor) || request.Actor.Trim().Length > MaxActorLength)
        {
            return new WebhookReplayDecision(
                false,
                $"Replay actor must be between 1 and {MaxActorLength} characters.",
                null);
        }

        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > MaxReasonLength)
        {
            return new WebhookReplayDecision(
                false,
                $"Replay reason must be between 1 and {MaxReasonLength} characters.",
                null);
        }

        if (!request.ReplayAuthorized)
        {
            return new WebhookReplayDecision(false, "Replay is not authorized.", null);
        }

        if (deadLetterReason == WebhookDeadLetterReason.SsrfBlocked)
        {
            return new WebhookReplayDecision(
                false,
                "SSRF-blocked webhook deliveries cannot be replayed.",
                null);
        }

        if (deadLetterReason == WebhookDeadLetterReason.PermanentRejection)
        {
            return new WebhookReplayDecision(
                false,
                "Permanently rejected webhook deliveries cannot be replayed.",
                null);
        }

        if (replayExpiresAt is not DateTimeOffset expiresAt)
        {
            return new WebhookReplayDecision(
                false,
                "No replay expiry window is recorded for this dead letter.",
                null);
        }

        if (now < deadLetteredAt)
        {
            return new WebhookReplayDecision(
                false,
                "Replay request timestamp precedes the dead-letter timestamp.",
                null);
        }

        if (now >= expiresAt)
        {
            return new WebhookReplayDecision(
                false,
                $"Replay window expired at {expiresAt:O}.",
                null);
        }

        return new WebhookReplayDecision(true, "Replay authorized within open window.", expiresAt);
    }

    private static TimeSpan ComputeExponentialDelay(TimeSpan baseDelay, TimeSpan maxDelay, int attemptNumber)
    {
        int shift = Math.Min(attemptNumber - 1, 30);
        double multiplier = Math.Pow(2, shift);
        double scaledTicks = baseDelay.Ticks * multiplier;
        if (scaledTicks >= maxDelay.Ticks)
        {
            return maxDelay;
        }

        return TimeSpan.FromTicks((long)scaledTicks);
    }

    private static string NormalizeHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return string.Empty;
        }

        string trimmed = host.Trim().TrimEnd('.');
        var idn = new IdnMapping();
        return idn.GetAscii(trimmed).ToLowerInvariant();
    }
}
