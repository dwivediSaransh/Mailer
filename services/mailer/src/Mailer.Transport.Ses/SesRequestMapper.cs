using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Amazon.SimpleEmailV2.Model;
using Mailer.Ports;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;

namespace Mailer.Transport.Ses;

/// <summary>
/// Provider configuration scoped to one route version: exactly one verified envelope sender and
/// one SES configuration set. The mapper never takes the sender or the configuration set from
/// the canonical envelope, so a submission cannot retarget the identity or the tracking
/// configuration. Construction validates both values and fails closed.
/// </summary>
public sealed record SesScopedConfig
{
    /// <summary>Upper bound for a verified sender address (RFC 5321 path-length limit).</summary>
    public const int MaxFromEmailAddressLength = 254;

    /// <summary>Upper bound for a SES configuration set name.</summary>
    public const int MaxConfigurationSetNameLength = 256;

    /// <summary>
    /// Creates a scoped configuration after validating the sender address and the configuration
    /// set name. No credential material is accepted or stored here; the adapter resolves AWS
    /// credentials through the SDK default chain.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// A value is blank, over-long, or contains a list, display-name, whitespace or control
    /// character.
    /// </exception>
    public SesScopedConfig(string fromEmailAddress, string configurationSetName)
    {
        FromEmailAddress = ValidateAddress("FromEmailAddress", fromEmailAddress);
        ConfigurationSetName = ValidateConfigurationSetName(configurationSetName);
    }

    /// <summary>Binds the provider tenant to one approved immutable SES route.</summary>
    public SesScopedConfig(string fromEmailAddress, string configurationSetName, string tenantName, RouteVersion route)
        : this(fromEmailAddress, configurationSetName)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (!route.IsEnabled || route.Verification != RouteVerificationState.Verified
            || route.Identity.Verification != SenderVerificationStatus.Verified || route.TransportKey != "ses-v2")
        {
            throw new ArgumentException("A provider tenant requires an enabled, verified SES route.", nameof(route));
        }

        if (string.IsNullOrEmpty(tenantName) || tenantName.Length > 64
            || tenantName.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
        {
            throw new ArgumentException("An SES tenant must contain 1–64 ASCII letters, digits, hyphens or underscores.", nameof(tenantName));
        }

        TenantName = tenantName;
        Route = route;
    }

    public string? TenantName { get; }
    internal RouteVersion? Route { get; }

    /// <summary>Verified envelope sender written to <c>FromEmailAddress</c>.</summary>
    public string FromEmailAddress { get; }

    /// <summary>Configuration set written to <c>ConfigurationSetName</c>.</summary>
    public string ConfigurationSetName { get; }

    private static string ValidateAddress(string propertyName, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{propertyName} is required.", propertyName);
        }

        if (value.Length > MaxFromEmailAddressLength || !IsValidBareAddress(value))
        {
            throw new ArgumentException(
                $"{propertyName} must be one bare address of at most {MaxFromEmailAddressLength} "
                + "characters, without list or display-name syntax.",
                propertyName);
        }

        return value;
    }

    private static string ValidateConfigurationSetName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("ConfigurationSetName is required.", nameof(value));
        }

        if (value.Length > MaxConfigurationSetNameLength)
        {
            throw new ArgumentException(
                $"ConfigurationSetName must be at most {MaxConfigurationSetNameLength} characters.",
                nameof(value));
        }

        if (value.Any(char.IsWhiteSpace) || value.Any(char.IsControl))
        {
            throw new ArgumentException(
                "ConfigurationSetName must not contain whitespace or control characters.",
                nameof(value));
        }

        if (value.Any(c => c is ',' or ';' or '<' or '>' or '"' or '\\'))
        {
            throw new ArgumentException(
                "ConfigurationSetName must not contain list, display-name or quoting syntax.",
                nameof(value));
        }

        return value;
    }

    /// <summary>
    /// True only for one bare address: no list separators, display names, angle brackets,
    /// quoting, whitespace or control characters, and exactly one '@' with a valid local part
    /// and dotted domain.
    /// </summary>
    internal static bool IsValidBareAddress(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxFromEmailAddressLength)
        {
            return false;
        }

        if (value.Any(char.IsWhiteSpace) || value.Any(char.IsControl))
        {
            return false;
        }

        if (value.Any(c => c is ',' or ';' or '<' or '>' or '"' or '\\'))
        {
            return false;
        }

        int at = value.IndexOf('@');
        if (at <= 0 || at != value.LastIndexOf('@'))
        {
            return false;
        }

        string localPart = value[..at];
        string domain = value[(at + 1)..];

        if (localPart.Length is 0 or > 64 || localPart[0] == '.' || localPart[^1] == '.' ||
            localPart.Contains(".."))
        {
            return false;
        }

        if (domain.Length == 0)
        {
            return false;
        }

        foreach (string label in domain.Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' ||
                label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Maps one canonical, provider-neutral <see cref="TransportSubmission"/> to an SES v2
/// <see cref="SendEmailRequest"/>.
/// </summary>
/// <remarks>
/// Guarantees:
/// - exactly one destination: the submission recipient is the only element of
///   <c>Destination.ToAddresses</c>; Cc and Bcc are never set;
/// - raw content: the rendered MIME octets are submitted verbatim as <c>Content.Raw</c>
///   (never re-encoded, never substituted by a <c>Simple</c> body);
/// - scoped identity/config: the sender and configuration set come exclusively from
///   <see cref="SesScopedConfig"/>, which is bound to one route version;
/// - opaque attempt tag: exactly one email tag, <c>attempt_id</c>, carrying the opaque
///   submission attempt id;
/// - no PII tags: recipient address, tenant, message id, content reference and metadata are
///   never emitted as tags or otherwise added to the request besides the single destination.
///
/// The submission envelope is validated before a provider-shaped object exists, so malformed
/// content or an expired envelope never reaches the adapter. This mapper performs no I/O, no
/// credential lookup and no provider call; it is a pure mapping.
/// </remarks>
public static class SesRequestMapper
{
    /// <summary>Name of the single SES message tag carrying the opaque attempt id.</summary>
    public const string AttemptTagKey = "attempt_id";

    /// <summary>Upper bound for a message tag value (SES limit).</summary>
    public const int MaxTagValueLength = 256;

    /// <summary>
    /// Maps a validated submission and a scoped provider configuration to one SES v2 send
    /// request.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="request"/> or <paramref name="config"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The submission is invalid (blank ids, empty or oversized MIME, expired, disallowed
    /// metadata), the recipient is not one bare address, the attempt id is blank/over-long or
    /// contains whitespace/control characters, or the scoped configuration is invalid.
    /// </exception>
    public static SendEmailRequest Map(TransportSubmission request, SesScopedConfig config)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(config);

        // Fail closed before constructing any provider-shaped object.
        TransportSubmission.Invariants.Validate(request);
        ValidateAttemptTag(request.AttemptId);
        ValidateRecipientAddress(request.Recipient.Address);
        if (config.Route is { } route
            && (request.TenantId != route.Scope.Tenant.Value || request.RouteVersionId != route.Id.Value))
        {
            throw new ArgumentException("The submission is outside the SES tenant's pinned route.", nameof(request));
        }

        // The exact rendered octets, wrapped read-only so the mapper cannot mutate the canonical
        // content after mapping.
        MemoryStream raw = new(request.RenderedMime, writable: false);

        return new SendEmailRequest
        {
            FromEmailAddress = config.FromEmailAddress,
            ConfigurationSetName = config.ConfigurationSetName,
            TenantName = config.TenantName,
            Destination = new Destination
            {
                ToAddresses = new List<string> { request.Recipient.Address },
            },
            Content = new EmailContent
            {
                Raw = new RawMessage
                {
                    Data = raw,
                },
            },
            EmailTags = new List<MessageTag>
            {
                new MessageTag
                {
                    Name = AttemptTagKey,
                    Value = request.AttemptId,
                },
            },
        };
    }

    private static void ValidateAttemptTag(string attemptId)
    {
        if (string.IsNullOrWhiteSpace(attemptId) || attemptId.Length > MaxTagValueLength)
        {
            throw new ArgumentException(
                $"AttemptId is required and must be at most {MaxTagValueLength} characters.",
                nameof(attemptId));
        }

        if (attemptId.Any(char.IsWhiteSpace) || attemptId.Any(char.IsControl))
        {
            throw new ArgumentException(
                "AttemptId must not contain whitespace or control characters (tag injection).",
                nameof(attemptId));
        }
    }

    private static void ValidateRecipientAddress(string address)
    {
        if (!SesScopedConfig.IsValidBareAddress(address))
        {
            throw new ArgumentException(
                "Recipient address must be one bare address, not a list or display name.",
                nameof(address));
        }
    }
}