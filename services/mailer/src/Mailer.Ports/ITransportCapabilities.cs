using System;
using System.Collections.Generic;

namespace Mailer.Ports;

/// <summary>
/// Explicit state of one transport capability. Support is never implied by a successful
/// submission and is never represented by a single success flag: an adapter reports every
/// capability it owns, including the ones it does not implement.
/// </summary>
public enum TransportCapabilityState
{
    Supported,
    Unsupported,
    Unknown
}

/// <summary>
/// One named capability with its explicit state. A reason is required whenever the
/// capability is not supported or cannot be determined, so a consumer can never mistake
/// silence for support.
/// </summary>
public sealed record TransportCapability
{
    public required string Name { get; init; }

    public required TransportCapabilityState State { get; init; }

    public string? Reason { get; init; }

    /// <summary>
    /// Applies the capability invariants. Names must be non-blank and unique within a
    /// report; a reason is required for Unsupported and Unknown and forbidden for
    /// Supported; diagnostics are bounded.
    /// </summary>
    public static class Invariants
    {
        public const int MaxReasonLength = 512;

        public static void Validate(TransportCapability capability)
        {
            ArgumentNullException.ThrowIfNull(capability);

            RequireValue(capability.Name, nameof(capability.Name));

            if (capability.State == TransportCapabilityState.Supported)
            {
                if (capability.Reason is not null)
                {
                    throw new ArgumentException(
                        "A Supported capability must not carry a reason.",
                        nameof(capability));
                }

                return;
            }

            if (string.IsNullOrWhiteSpace(capability.Reason))
            {
                throw new ArgumentException(
                    $"Capability '{capability.Name}' must state why it is {capability.State}.",
                    nameof(capability));
            }

            if (capability.Reason.Length > MaxReasonLength)
            {
                throw new ArgumentException(
                    $"Capability reason must be at most {MaxReasonLength} characters.",
                    nameof(capability));
            }
        }

        private static void RequireValue(string? value, string propertyName)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"{propertyName} is required.", propertyName);
            }
        }
    }
}

/// <summary>
/// A transport's complete capability declaration. Consumers must treat Unsupported and
/// Unknown as "do not use this path"; an undeclared name is also not support.
/// </summary>
public sealed record TransportCapabilities
{
    public required string TransportInstanceId { get; init; }

    public required IReadOnlyList<TransportCapability> Capabilities { get; init; }

    /// <summary>
    /// Exact, ordinal lookup. Null means the name was not declared; callers must treat a
    /// null result as Unsupported (deny by default) rather than assume support.
    /// </summary>
    public TransportCapability? Find(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        foreach (TransportCapability capability in Capabilities)
        {
            if (string.Equals(capability.Name, name, StringComparison.Ordinal))
            {
                return capability;
            }
        }

        return null;
    }

    /// <summary>Neutral capability names a transport may declare.</summary>
    public static class KnownCapabilityNames
    {
        public const string Submit = "submit";

        public const string BatchSubmit = "batch_submit";

        public const string FeedbackWebhook = "feedback_webhook";

        public const string AsyncBounce = "async_bounce";

        public const string Complaint = "complaint";

        public const string ScheduledSend = "scheduled_send";

        public const string IdempotentSubmit = "idempotent_submit";

        public const string RetryAfter = "retry_after";
    }

    /// <summary>
    /// Applies the report invariants: non-blank instance id, at least one capability, and
    /// valid per-capability entries with no duplicate names.
    /// </summary>
    public static class Invariants
    {
        public static void Validate(TransportCapabilities capabilities)
        {
            ArgumentNullException.ThrowIfNull(capabilities);

            if (string.IsNullOrWhiteSpace(capabilities.TransportInstanceId))
            {
                throw new ArgumentException(
                    "TransportInstanceId is required.",
                    nameof(capabilities));
            }

            if (capabilities.Capabilities is null || capabilities.Capabilities.Count == 0)
            {
                throw new ArgumentException(
                    "A capability report must declare at least one capability.",
                    nameof(capabilities));
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (TransportCapability capability in capabilities.Capabilities)
            {
                if (!seen.Add(capability.Name))
                {
                    throw new ArgumentException(
                        $"Duplicate capability '{capability.Name}'.",
                        nameof(capabilities));
                }

                TransportCapability.Invariants.Validate(capability);
            }
        }
    }
}