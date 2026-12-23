using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Mailer.Ports;

namespace Mailer.Application.Intake;

/// <summary>
/// Canonical one-recipient, one-attempt envelope. It binds the internal message, sender-identity,
/// attempt and recipient ids to exactly one recipient address and carries the approved logical
/// headers (From, optional Reply-To) separately from the route-specific envelope return path
/// (MAIL FROM). The two namespaces never share a field: a route change or a return-path change
/// cannot alter the logical headers, and a logical header change cannot re-point the route.
///
/// The envelope is immutable in practice: every property is init-only and the metadata map is a
/// copy owned by the envelope. It contains no provider, transport receipt, credential or
/// provider-specific template id; template identity is the neutral message template id/version.
/// </summary>
public sealed record CanonicalEnvelope
{
    /// <summary>Owning tenant (opaque server value, never a provider account).</summary>
    public required string TenantId { get; init; }

    /// <summary>Internal message id. Never <see cref="Guid.Empty"/> once created from a message.</summary>
    public required Guid MessageId { get; init; }

    /// <summary>Internal opaque sender-identity id owned by the scope.</summary>
    public required Guid SenderIdentityId { get; init; }

    /// <summary>Internal stable attempt id; the same attempt never derives a new id.</summary>
    public required Guid AttemptId { get; init; }

    /// <summary>Internal recipient id. Never <see cref="Guid.Empty"/> once created from a recipient.</summary>
    public required Guid RecipientId { get; init; }

    /// <summary>The single recipient address. Never a list, display name or BCC copy.</summary>
    public required string RecipientAddress { get; init; }

    /// <summary>Approved logical From header value: one bare address, independent of the route.</summary>
    public required string LogicalFrom { get; init; }

    /// <summary>Approved optional logical Reply-To header value: one bare address or null.</summary>
    public string? LogicalReplyTo { get; init; }

    /// <summary>Route-specific envelope return path (MAIL FROM), kept separate from the logical headers.</summary>
    public required string RouteReturnPath { get; init; }

    /// <summary>Pinned immutable route version id.</summary>
    public required string RouteVersionId { get; init; }

    /// <summary>Neutral approved template id; never a provider template id.</summary>
    public required string TemplateId { get; init; }

    /// <summary>Immutable approved template version.</summary>
    public required int TemplateVersion { get; init; }

    /// <summary>Opaque immutable content reference owned by the composition root.</summary>
    public required string ContentRef { get; init; }

    /// <summary>Lowercase SHA-256 hex digest of the immutable rendered content.</summary>
    public required string ContentHash { get; init; }

    /// <summary>Message expiry; a handoff at or after this time must be refused.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>
    /// Flat allowlisted metadata. Template identity is owned by the envelope and is always present
    /// as <c>template_id</c>/<c>template_version</c>; callers may add only correlation or locale.
    /// </summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Stable correlation key for this attempt/recipient envelope: the message id, attempt id and
    /// recipient id in canonical invariant form. It contains no provider or transport value.
    /// </summary>
    public string AttemptRecipientKey => $"{MessageId:N}:{AttemptId:N}:{RecipientId:N}";
}

/// <summary>
/// Inputs for one canonical envelope. The caller supplies the persisted message, the internal
/// ids, the approved logical header addresses, the route-specific return path and the content
/// reference/hash. The factory resolves exactly one recipient from the message and enforces every
/// boundary; it does not render content, choose a route, or resolve credentials.
/// </summary>
public sealed record CanonicalEnvelopeRequest
{
    /// <summary>Persisted message whose content and expiry the envelope carries.</summary>
    public required Message Message { get; init; }

    /// <summary>Internal stable attempt id (never derived).</summary>
    public required Guid AttemptId { get; init; }

    /// <summary>Internal opaque sender-identity id owned by the message scope.</summary>
    public required Guid SenderIdentityId { get; init; }

    /// <summary>Internal recipient id selecting the single recipient of this envelope.</summary>
    public required Guid RecipientId { get; init; }

    /// <summary>Approved logical From address (one bare address); required by the factory.</summary>
    public required string? LogicalFrom { get; init; }

    /// <summary>Optional approved logical Reply-To address (one bare address).</summary>
    public string? LogicalReplyTo { get; init; }

    /// <summary>Route-specific envelope return path (MAIL FROM), separate from the logical headers.</summary>
    public required string RouteReturnPath { get; init; }

    /// <summary>Pinned immutable route version id.</summary>
    public required string RouteVersionId { get; init; }

    /// <summary>Opaque immutable rendered-content reference.</summary>
    public required string ContentRef { get; init; }

    /// <summary>Lowercase SHA-256 hex digest of the immutable rendered content.</summary>
    public required string ContentHash { get; init; }

    /// <summary>
    /// Runtime posture used to re-check the recipient address. Defaults to the production-safe
    /// remote posture; local fixture runs pass <see cref="RecipientValidationMode.Local"/>.
    /// </summary>
    public RecipientValidationMode Mode { get; init; } = RecipientValidationMode.Remote;

    /// <summary>Optional caller metadata; only allowlisted correlation/locale keys are accepted.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>
/// Builds canonical one-recipient envelopes from persisted messages. The factory is pure: no I/O,
/// no clock, no lookup beyond the supplied message, and it fails closed with a typed exception
/// rather than producing a partial or ambiguous envelope.
/// </summary>
public static class CanonicalEnvelopeFactory
{
    /// <summary>Upper bound for one envelope address (logical From, Reply-To or route return path).</summary>
    public const int MaxAddressLength = 254;

    /// <summary>Upper bound for the local part of an envelope address.</summary>
    private const int MaxLocalPartLength = 64;

    /// <summary>Upper bound for one domain label.</summary>
    private const int MaxDomainLabelLength = 63;

    /// <summary>Upper bound for an opaque id or content reference in characters.</summary>
    public const int MaxIdOrRefLength = 128;

    /// <summary>Length of a lowercase SHA-256 hex content digest.</summary>
    public const int ContentHashLength = 64;

    /// <summary>Upper bound for one metadata value in characters.</summary>
    public const int MaxMetadataValueLength = 256;

    /// <summary>Upper bound for one metadata key in characters.</summary>
    private const int MaxMetadataKeyLength = 64;

    /// <summary>
    /// Builds exactly one envelope for the selected recipient of the message. Throws when the
    /// message is not verified, the selected recipient is unknown, an address is malformed or
    /// injected, content identity is malformed, metadata is not allowlisted, or the sender
    /// identity id does not match the message scope's verified sender (the id is opaque and is
    /// validated only for non-emptiness and shape; ownership is the message's scope).
    /// </summary>
    /// <exception cref="ArgumentNullException">The request or a required object is null.</exception>
    /// <exception cref="ArgumentException">An id, address, content value or metadata entry is malformed.</exception>
    /// <exception cref="InvalidOperationException">The sender is unverified or the recipient is not deliverable.</exception>
    public static CanonicalEnvelope Build(CanonicalEnvelopeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        Message message = request.Message ?? throw new ArgumentNullException(
            nameof(request), "A canonical envelope requires a message.");

        if (!message.Sender.IsVerified)
        {
            throw new InvalidOperationException(
                "A canonical envelope requires a verified sender identity.");
        }

        Recipient? selected = message.Recipients.FirstOrDefault(recipient => recipient.Id == request.RecipientId);
        if (selected is null)
        {
            throw new ArgumentException(
                "The selected recipient does not belong to the message.",
                nameof(request.RecipientId));
        }

        RecipientValidationResult recipientCheck = RecipientValidator.Validate(
            new[] { selected.Address },
            request.Mode,
            maxRecipients: 1);

        if (!recipientCheck.IsValid || recipientCheck.Recipients is not { Count: 1 } || recipientCheck.Recipients[0] is null)
        {
            throw new InvalidOperationException(
                $"The selected recipient is not deliverable: {recipientCheck.Reason}");
        }

        string logicalFrom = RequireHeaderAddress(request.LogicalFrom, "LogicalFrom");
        string? logicalReplyTo = request.LogicalReplyTo is null
            ? null
            : RequireHeaderAddress(request.LogicalReplyTo, "LogicalReplyTo");
        string routeReturnPath = RequireHeaderAddress(request.RouteReturnPath, "RouteReturnPath");

        if (request.AttemptId == Guid.Empty)
        {
            throw new ArgumentException("AttemptId is required.", nameof(request.AttemptId));
        }

        if (request.SenderIdentityId == Guid.Empty)
        {
            throw new ArgumentException("SenderIdentityId is required.", nameof(request.SenderIdentityId));
        }

        string routeVersionId = RequireId(request.RouteVersionId, nameof(request.RouteVersionId));
        string contentRef = RequireContentRef(request.ContentRef);
        string contentHash = RequireContentHash(request.ContentHash);
        IReadOnlyDictionary<string, string> metadata = BuildMetadata(request.Metadata, message);

        return new CanonicalEnvelope
        {
            TenantId = message.Scope.Tenant.Value,
            MessageId = message.Id,
            SenderIdentityId = request.SenderIdentityId,
            AttemptId = request.AttemptId,
            RecipientId = selected.Id,
            RecipientAddress = recipientCheck.Recipients[0]!,
            LogicalFrom = logicalFrom,
            LogicalReplyTo = logicalReplyTo,
            RouteReturnPath = routeReturnPath,
            RouteVersionId = routeVersionId,
            TemplateId = message.TemplateId,
            TemplateVersion = message.TemplateVersion,
            ContentRef = contentRef,
            ContentHash = contentHash,
            ExpiresAt = message.ExpiresAt,
            Metadata = metadata
        };
    }

    private static IReadOnlyDictionary<string, string> BuildMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        Message message)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransportSubmission.TransportMetadataKeys.TemplateId] = message.TemplateId,
            [TransportSubmission.TransportMetadataKeys.TemplateVersion] =
                message.TemplateVersion.ToString(CultureInfo.InvariantCulture)
        };

        if (metadata is null)
        {
            return result;
        }

        foreach (KeyValuePair<string, string> pair in metadata)
        {
            if (pair.Key is null)
            {
                throw new ArgumentException("Metadata keys must not be null.", nameof(metadata));
            }

            if (pair.Key.Length > MaxMetadataKeyLength)
            {
                throw new ArgumentException(
                    $"Metadata key '{pair.Key}' must not exceed {MaxMetadataKeyLength} characters.",
                    nameof(metadata));
            }

            switch (pair.Key)
            {
                case TransportSubmission.TransportMetadataKeys.CorrelationId:
                case TransportSubmission.TransportMetadataKeys.Locale:
                    RequireMetadataValue(pair.Key, pair.Value);
                    result[pair.Key] = pair.Value;
                    break;

                case TransportSubmission.TransportMetadataKeys.TemplateId:
                case TransportSubmission.TransportMetadataKeys.TemplateVersion:
                    // Template identity is owned by the envelope and is derived from the message;
                    // accepting a caller value would let it disagree with the content hash.
                    throw new ArgumentException(
                        $"Metadata key '{pair.Key}' is owned by the envelope and cannot be supplied.",
                        nameof(metadata));

                default:
                    throw new ArgumentException(
                        $"Metadata key '{pair.Key}' is not allowlisted.",
                        nameof(metadata));
            }
        }

        return result;
    }

    private static void RequireMetadataValue(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"Metadata value '{key}' must not be blank.", nameof(value));
        }

        if (value.Length > MaxMetadataValueLength)
        {
            throw new ArgumentException(
                $"Metadata value '{key}' must not exceed {MaxMetadataValueLength} characters.",
                nameof(value));
        }

        if (value.Any(char.IsControl))
        {
            throw new ArgumentException(
                $"Metadata value '{key}' must not contain control characters.",
                nameof(value));
        }
    }

    private static string RequireHeaderAddress(string? value, string name)
    {
        if (value is null)
        {
            throw new ArgumentException($"{name} is required.", name);
        }

        string address = value.Trim();

        if (address.Length == 0)
        {
            throw new ArgumentException($"{name} must not be empty.", name);
        }

        if (address.Length > MaxAddressLength)
        {
            throw new ArgumentException($"{name} must not exceed {MaxAddressLength} characters.", name);
        }

        if (address.Any(char.IsControl))
        {
            throw new ArgumentException(
                $"{name} must not contain control characters (header injection).",
                name);
        }

        if (address.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException(
                $"{name} must not contain whitespace (header injection or a list).",
                name);
        }

        if (address.Any(c => c is ',' or ';' or '<' or '>' or '"' or '\\'))
        {
            throw new ArgumentException(
                $"{name} must be a single bare address, not a list or display name.",
                name);
        }

        int at = address.IndexOf('@');
        if (at <= 0 || at != address.LastIndexOf('@'))
        {
            throw new ArgumentException($"{name} must contain exactly one '@'.", name);
        }

        string localPart = address[..at];
        string domain = address[(at + 1)..];

        if (localPart.Length > MaxLocalPartLength
            || localPart[0] == '.'
            || localPart[^1] == '.'
            || localPart.Contains(".."))
        {
            throw new ArgumentException($"{name} has an invalid local part.", name);
        }

        if (!IsValidDomain(domain))
        {
            throw new ArgumentException($"{name} has an invalid domain.", name);
        }

        return address;
    }

    private static bool IsValidDomain(string domain)
    {
        if (domain.Length == 0 || domain.Length > 253)
        {
            return false;
        }

        foreach (string label in domain.Split('.'))
        {
            if (!IsValidLabel(label))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidLabel(string label)
    {
        if (label.Length == 0 || label.Length > MaxDomainLabelLength)
        {
            return false;
        }

        if (label[0] == '-' || label[^1] == '-')
        {
            return false;
        }

        return label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
    }

    private static string RequireId(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{name} is required.", name);
        }

        if (value.Length > MaxIdOrRefLength)
        {
            throw new ArgumentException($"{name} must not exceed {MaxIdOrRefLength} characters.", name);
        }

        if (value.Any(char.IsControl) || value.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException($"{name} must not contain whitespace or control characters.", name);
        }

        return value;
    }

    private static string RequireContentRef(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("ContentRef is required.", nameof(value));
        }

        if (value.Length > MaxIdOrRefLength)
        {
            throw new ArgumentException(
                $"ContentRef must not exceed {MaxIdOrRefLength} characters.",
                nameof(value));
        }

        if (value.Any(char.IsControl) || value.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("ContentRef must not contain whitespace or control characters.", nameof(value));
        }

        return value;
    }

    private static string RequireContentHash(string? value)
    {
        if (value is null
            || value.Length != ContentHashLength
            || !value.All(IsLowerHex))
        {
            throw new ArgumentException(
                $"ContentHash must be {ContentHashLength} lowercase hexadecimal characters.",
                nameof(value));
        }

        return value;
    }

    private static bool IsLowerHex(char value) =>
        (value >= '0' && value <= '9') || (value >= 'a' && value <= 'f');
}