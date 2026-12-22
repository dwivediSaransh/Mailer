using System;
using System.Linq;
using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Suppression;

/// <summary>
/// Confirmed, durable suppression reasons. There is deliberately no transient or temporary
/// member: a greylisting, mailbox-busy or other retryable delivery failure is not a suppression
/// and must never be persisted here. Only a confirmed hard invalid recipient or a verified
/// complaint ends a future attempt for the addressed recipient.
/// </summary>
public enum SuppressionReason
{
    InvalidRecipient = 0,
    Complaint = 1
}

/// <summary>
/// The scope a suppression record applies to. Global is platform-wide and carries no tenancy
/// parts; tenant, app and stream narrow the block to exactly the components supplied. A narrower
/// scope does not override a broader one: a stream block is still evaluated for its own stream,
/// and a tenant block is evaluated for every stream and app inside that tenant.
/// </summary>
public enum SuppressionScopeKind
{
    Global = 0,
    Tenant = 1,
    App = 2,
    Stream = 3
}

/// <summary>
/// One durable suppression entry: a confirmed reason, the scope it was observed in, the normalized
/// recipient and the verified source event it came from. The record is immutable and carries no
/// provider, transport or receipt identifier. It is created only through <see cref="Create"/> or
/// <see cref="CreateGlobal"/>, both of which reject transient-looking reasons, malformed
/// recipients and incomplete scope components, so a transient failure cannot enter the ledger.
/// </summary>
public sealed record SuppressionRecord
{
    public const int MaxRecipientLength = 254;

    public Guid Id { get; }

    public SuppressionScopeKind ScopeKind { get; }

    public string? TenantId { get; }

    public string? AppId { get; }

    public string? StreamId { get; }

    /// <summary>
    /// The normalized recipient address. Never empty, padded or containing whitespace or control
    /// characters; the intake normalizer owns address syntax before this record is built.
    /// </summary>
    public string Recipient { get; }

    public SuppressionReason Reason { get; }

    /// <summary>
    /// The source namespace of the verified feedback event, or null when the block was created
    /// programmatically (for example a platform abuse review). Never both present and empty.
    /// </summary>
    public string? SourceNamespace { get; }

    /// <summary>The source event id, or null when the block was created programmatically.</summary>
    public string? SourceEventId { get; }

    public DateTimeOffset CreatedAt { get; }

    private SuppressionRecord(
        Guid id,
        SuppressionScopeKind scopeKind,
        string? tenantId,
        string? appId,
        string? streamId,
        string recipient,
        SuppressionReason reason,
        string? sourceNamespace,
        string? sourceEventId,
        DateTimeOffset createdAt)
    {
        Id = id;
        ScopeKind = scopeKind;
        TenantId = tenantId;
        AppId = appId;
        StreamId = streamId;
        Recipient = recipient;
        Reason = reason;
        SourceNamespace = sourceNamespace;
        SourceEventId = sourceEventId;
        CreatedAt = createdAt;
    }

    /// <summary>
    /// Builds a suppression scoped to one exact tenant/app/stream. The scope must be non-default
    /// and every component must already be valid (<see cref="Scope.Create"/> enforces this), so a
    /// scoped block can never be stored with a missing component.
    /// </summary>
    /// <exception cref="ArgumentException">The scope is default, the recipient is malformed, a
    /// source identifier is empty, or the reason is not a confirmed suppression reason.</exception>
    public static SuppressionRecord Create(
        Scope scope,
        string recipient,
        SuppressionReason reason,
        string sourceNamespace,
        string sourceEventId,
        DateTimeOffset createdAt)
    {
        if (scope == default)
        {
            throw new ArgumentException("A scoped suppression requires a non-default tenancy grant.", nameof(scope));
        }

        if (string.IsNullOrWhiteSpace(sourceNamespace))
        {
            throw new ArgumentException("A sourced suppression requires a non-empty source namespace.", nameof(sourceNamespace));
        }

        if (string.IsNullOrWhiteSpace(sourceEventId))
        {
            throw new ArgumentException("A sourced suppression requires a non-empty source event id.", nameof(sourceEventId));
        }

        return Build(
            SuppressionScopeKind.Stream,
            scope.Tenant.Value,
            scope.App.Value,
            scope.Stream.Value,
            recipient,
            reason,
            sourceNamespace,
            sourceEventId,
            createdAt);
    }

    /// <summary>
    /// Builds a platform-wide block (global abuse hold) that applies to every tenant and stream.
    /// Programmatic blocks carry no source event because there is no single feedback event to dedupe.
    /// </summary>
    /// <exception cref="ArgumentException">The recipient is malformed or the reason is not a
    /// confirmed suppression reason.</exception>
    public static SuppressionRecord CreateGlobal(
        string recipient,
        SuppressionReason reason,
        DateTimeOffset createdAt)
    {
        return Build(
            SuppressionScopeKind.Global,
            null,
            null,
            null,
            recipient,
            reason,
            null,
            null,
            createdAt);
    }

    /// <summary>
    /// Builds a block scoped to one tenant across every app and stream in it. A tenant block
    /// must not carry app or stream parts; the store persists only the tenant column for it.
    /// </summary>
    /// <exception cref="ArgumentException">The tenant is default, the recipient is malformed,
    /// a source identifier is empty, or the reason is not a confirmed suppression reason.</exception>
    public static SuppressionRecord CreateTenant(
        TenantId tenant,
        string recipient,
        SuppressionReason reason,
        string sourceNamespace,
        string sourceEventId,
        DateTimeOffset createdAt)
    {
        if (tenant == default)
        {
            throw new ArgumentException("A tenant-scoped suppression requires a non-default tenant.", nameof(tenant));
        }

        return Build(
            SuppressionScopeKind.Tenant,
            tenant.Value,
            null,
            null,
            recipient,
            reason,
            sourceNamespace,
            sourceEventId,
            createdAt);
    }

    /// <summary>
    /// Builds a block scoped to one app inside a tenant, across every stream in that app.
    /// </summary>
    /// <exception cref="ArgumentException">The tenant or app is default/malformed, the recipient
    /// is malformed, a source identifier is empty, or the reason is not a confirmed reason.</exception>
    public static SuppressionRecord CreateApp(
        TenantId tenant,
        AppId app,
        string recipient,
        SuppressionReason reason,
        string sourceNamespace,
        string sourceEventId,
        DateTimeOffset createdAt)
    {
        if (tenant == default)
        {
            throw new ArgumentException("An app-scoped suppression requires a non-default tenant.", nameof(tenant));
        }

        if (app == default)
        {
            throw new ArgumentException("An app-scoped suppression requires a non-default app.", nameof(app));
        }

        return Build(
            SuppressionScopeKind.App,
            tenant.Value,
            app.Value,
            null,
            recipient,
            reason,
            sourceNamespace,
            sourceEventId,
            createdAt);
    }

    /// <summary>
    /// Reconstructs a persisted row with its original identity, validating every value before
    /// the lookup result is returned so a corrupt or partial row cannot enter a decision. Only the
    /// store calls this; normal creation goes through Create, CreateTenant, CreateApp or CreateGlobal.
    /// </summary>
    /// <exception cref="ArgumentException">Any field is missing, malformed or an unknown enum value.</exception>
    public static SuppressionRecord Restore(
        Guid id,
        SuppressionScopeKind scopeKind,
        string? tenantId,
        string? appId,
        string? streamId,
        string recipient,
        SuppressionReason reason,
        string? sourceNamespace,
        string? sourceEventId,
        DateTimeOffset createdAt)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A persisted suppression requires a non-empty identifier.", nameof(id));
        }

        if (!Enum.IsDefined(scopeKind))
        {
            throw new ArgumentException($"Unknown suppression scope '{scopeKind}'.", nameof(scopeKind));
        }

        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentException($"Unknown suppression reason '{reason}'.", nameof(reason));
        }

        var normalized = NormalizeRecipient(recipient);
        ValidateScopeParts(scopeKind, tenantId, appId, streamId);
        ValidateSource(sourceNamespace, sourceEventId);

        if (createdAt == default)
        {
            throw new ArgumentException("A persisted suppression requires an explicit creation time.", nameof(createdAt));
        }

        return new SuppressionRecord(
            id,
            scopeKind,
            tenantId,
            appId,
            streamId,
            normalized,
            reason,
            sourceNamespace,
            sourceEventId,
            createdAt);
    }

    /// <summary>
    /// Parses a reason text. Only the two confirmed spellings are accepted; transient text such as
    /// "transient", "mailbox_full" or "temporary" fails and yields <see cref="SuppressionReason.InvalidRecipient"/>
    /// only through the caller-chosen default, never by silently mapping unknown text to a block.
    /// </summary>
    public static bool TryParseReason(string? text, out SuppressionReason reason)
    {
        switch (text)
        {
            case "invalid_recipient":
                reason = SuppressionReason.InvalidRecipient;
                return true;
            case "complaint":
                reason = SuppressionReason.Complaint;
                return true;
            default:
                reason = default;
                return false;
        }
    }

    /// <summary>
    /// Reports whether this record blocks the exact scope. Global blocks always apply; tenant,
    /// app and stream blocks apply only when every component they cover matches.
    /// </summary>
    public bool AppliesTo(Scope scope)
    {
        if (scope == default)
        {
            return false;
        }

        return ScopeKind switch
        {
            SuppressionScopeKind.Global => true,
            SuppressionScopeKind.Tenant => string.Equals(TenantId, scope.Tenant.Value, StringComparison.Ordinal),
            SuppressionScopeKind.App => string.Equals(TenantId, scope.Tenant.Value, StringComparison.Ordinal)
                && string.Equals(AppId, scope.App.Value, StringComparison.Ordinal),
            SuppressionScopeKind.Stream => string.Equals(TenantId, scope.Tenant.Value, StringComparison.Ordinal)
                && string.Equals(AppId, scope.App.Value, StringComparison.Ordinal)
                && string.Equals(StreamId, scope.Stream.Value, StringComparison.Ordinal),
            _ => false
        };
    }

    private static SuppressionRecord Build(
        SuppressionScopeKind scopeKind,
        string? tenantId,
        string? appId,
        string? streamId,
        string recipient,
        SuppressionReason reason,
        string? sourceNamespace,
        string? sourceEventId,
        DateTimeOffset createdAt)
    {
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentException($"Unknown suppression reason '{reason}'.", nameof(reason));
        }

        var normalized = NormalizeRecipient(recipient);
        ValidateScopeParts(scopeKind, tenantId, appId, streamId);
        ValidateSource(sourceNamespace, sourceEventId);

        if (createdAt == default)
        {
            throw new ArgumentException("A suppression record requires an explicit creation time.", nameof(createdAt));
        }

        return new SuppressionRecord(
            Guid.NewGuid(),
            scopeKind,
            tenantId,
            appId,
            streamId,
            normalized,
            reason,
            sourceNamespace,
            sourceEventId,
            createdAt);
    }

    private static string NormalizeRecipient(string recipient)
    {
        if (string.IsNullOrWhiteSpace(recipient))
        {
            throw new ArgumentException("A suppression record requires a recipient address.", nameof(recipient));
        }

        var normalized = recipient.Trim();
        if (normalized.Length is 0 or > MaxRecipientLength)
        {
            throw new ArgumentException($"A recipient must be between 1 and {MaxRecipientLength} characters.", nameof(recipient));
        }

        if (normalized.Any(char.IsWhiteSpace) || normalized.Any(char.IsControl))
        {
            throw new ArgumentException("A recipient must not contain whitespace or control characters.", nameof(recipient));
        }

        if (!normalized.Contains('@'))
        {
            throw new ArgumentException("A recipient must contain an address separator.", nameof(recipient));
        }

        return normalized;
    }

    private static void ValidateScopeParts(
        SuppressionScopeKind scopeKind,
        string? tenantId,
        string? appId,
        string? streamId)
    {
        if (scopeKind == SuppressionScopeKind.Tenant && string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("A tenant-scoped suppression requires a tenant identifier.", nameof(tenantId));
        }

        if (scopeKind is SuppressionScopeKind.App or SuppressionScopeKind.Stream)
        {
            if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(appId))
            {
                throw new ArgumentException("A scoped suppression requires tenant and app identifiers.", nameof(tenantId));
            }

            if (scopeKind == SuppressionScopeKind.Stream && string.IsNullOrWhiteSpace(streamId))
            {
                throw new ArgumentException("A stream suppression requires a stream identifier.", nameof(streamId));
            }
        }

        if (scopeKind == SuppressionScopeKind.Global && (tenantId is not null || appId is not null || streamId is not null))
        {
            throw new ArgumentException("A global block carries no tenancy components.", nameof(tenantId));
        }
    }

    private static void ValidateSource(string? sourceNamespace, string? sourceEventId)
    {
        if (sourceNamespace is null && sourceEventId is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(sourceNamespace) || string.IsNullOrWhiteSpace(sourceEventId))
        {
            throw new ArgumentException("A sourced block requires both a namespace and an event id.", nameof(sourceEventId));
        }

        if (sourceNamespace.Length is > 100 or 0 || sourceEventId.Length is > 200 or 0)
        {
            throw new ArgumentException("Source identifiers exceed their allowed length.", nameof(sourceEventId));
        }
    }
}