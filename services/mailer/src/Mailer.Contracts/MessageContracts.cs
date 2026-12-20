using System;
using System.Collections.Generic;

namespace Mailer.Contracts;

/// <summary>
/// Stable intake contract for POST /v1/messages. Identifiers are opaque strings owned by the
/// server or the caller; this contract carries no provider, transport or receipt data.
/// </summary>
public sealed record MessageIntakeDto
{
    public required string SenderIdentityId { get; init; }

    public required IList<MessageRecipientDto> Recipients { get; init; }

    public required string TemplateId { get; init; }

    public required int TemplateVersion { get; init; }

    public IReadOnlyDictionary<string, string> Variables { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Optional UTC expiry; when omitted the server applies its configured default.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Optional bounded opaque client reference; never a provider identifier.</summary>
    public string? CorrelationId { get; init; }
}

public sealed record MessageRecipientDto
{
    public required string Address { get; init; }
}

/// <summary>Stable 202 Accepted response: message id, queue state, opaque recipient ids and acceptance time.</summary>
public sealed record MessageAcceptedDto
{
    public required string MessageId { get; init; }

    public required string Status { get; init; }

    public required IList<string> RecipientIds { get; init; }

    public required DateTimeOffset AcceptedAt { get; init; }
}

/// <summary>Stable GET /v1/messages/{messageId} aggregate: per-recipient facts and status, no provider details.</summary>
public sealed record MessageStatusDto
{
    public required string MessageId { get; init; }

    public required string Status { get; init; }

    public required string TemplateId { get; init; }

    public required int TemplateVersion { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public required IList<RecipientStatusDto> Recipients { get; init; }
}

public sealed record RecipientStatusDto
{
    public required string RecipientId { get; init; }

    public required string Status { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }
}