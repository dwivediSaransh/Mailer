using System;

namespace Mailer.Application.Intake;

/// <summary>
/// Conservative local intake limits frozen from the API contract: 10 recipients per request,
/// 64 KiB JSON request body, 256 KiB composed message, a default 10-minute expiry inside a
/// 24-hour maximum window, and a 30-second retry hint when the per-stream quota is exhausted.
/// The values are policy constants; the store and transport remain responsible for enforcement
/// at the boundary. Every instance validates its own bounds so an invalid configuration cannot
/// silently admit an unbounded request.
/// </summary>
public sealed record IntakeLimits
{
    public const int DefaultMaxRecipients = 10;

    public const int DefaultMaxBodyBytes = 64 * 1024;

    public const int DefaultMaxComposedMessageBytes = 256 * 1024;

    public const int DefaultExpiryMinutes = 10;

    public const int MaxExpiryHours = 24;

    public static readonly TimeSpan DefaultExpiryWindow = TimeSpan.FromMinutes(DefaultExpiryMinutes);

    public static readonly TimeSpan MaxExpiryWindow = TimeSpan.FromHours(MaxExpiryHours);

    public const int DefaultQuotaRetryAfterSeconds = 30;

    public int MaxRecipients { get; }

    public int MaxBodyBytes { get; }

    public int MaxComposedMessageBytes { get; }

    public TimeSpan DefaultExpiry { get; }

    public TimeSpan MaxExpiry { get; }

    public int QuotaRetryAfterSeconds { get; }

    public IntakeLimits(
        int maxRecipients = DefaultMaxRecipients,
        int maxBodyBytes = DefaultMaxBodyBytes,
        int maxComposedMessageBytes = DefaultMaxComposedMessageBytes,
        TimeSpan? defaultExpiry = null,
        TimeSpan? maxExpiry = null,
        int quotaRetryAfterSeconds = DefaultQuotaRetryAfterSeconds)
    {
        if (maxRecipients < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxRecipients), maxRecipients, "The recipient cap must be at least one.");
        }

        if (maxBodyBytes < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxBodyBytes), maxBodyBytes, "The request body cap must be at least one byte.");
        }

        if (maxComposedMessageBytes < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxComposedMessageBytes), maxComposedMessageBytes,
                "The composed message cap must be at least one byte.");
        }

        var resolvedDefaultExpiry = defaultExpiry ?? DefaultExpiryWindow;
        var resolvedMaxExpiry = maxExpiry ?? MaxExpiryWindow;

        if (resolvedDefaultExpiry <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(defaultExpiry), resolvedDefaultExpiry, "The default expiry must be positive.");
        }

        if (resolvedMaxExpiry <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxExpiry), resolvedMaxExpiry, "The maximum expiry must be positive.");
        }

        if (resolvedDefaultExpiry > resolvedMaxExpiry)
        {
            throw new ArgumentOutOfRangeException(
                nameof(defaultExpiry), resolvedDefaultExpiry,
                "The default expiry cannot exceed the maximum expiry.");
        }

        if (quotaRetryAfterSeconds < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(quotaRetryAfterSeconds), quotaRetryAfterSeconds,
                "The quota retry hint must be at least one second.");
        }

        MaxRecipients = maxRecipients;
        MaxBodyBytes = maxBodyBytes;
        MaxComposedMessageBytes = maxComposedMessageBytes;
        DefaultExpiry = resolvedDefaultExpiry;
        MaxExpiry = resolvedMaxExpiry;
        QuotaRetryAfterSeconds = quotaRetryAfterSeconds;
    }

    public static IntakeLimits Default { get; } = new();
}