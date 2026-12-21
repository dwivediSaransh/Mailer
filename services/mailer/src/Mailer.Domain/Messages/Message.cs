using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Messages;

/// <summary>
/// Immutable logical message: one validated sender in exactly one tenancy scope, a rendered template
/// version, its bounded variables and its recipient list. The content hash is derived from the
/// canonical content (scope, sender, template, variables and recipients) and is never settable, so a
/// persisted message cannot silently change what it means. Ids are opaque; no transport receipt,
/// provider value or dispatch id is part of a business id or of the content hash.
/// </summary>
public sealed class Message
{
    /// <summary>Maximum accepted template id length in characters.</summary>
    public const int MaxTemplateIdLength = IdentifierRules.MaxLength;

    /// <summary>Maximum accepted variable count per message.</summary>
    public const int MaxVariables = 100;

    /// <summary>Maximum accepted length of one variable value in characters.</summary>
    public const int MaxVariableValueLength = 4096;

    /// <summary>Maximum accepted recipient count per message.</summary>
    public const int MaxRecipients = 500;

    /// <summary>Length of a SHA-256 content hash in hexadecimal characters.</summary>
    public const int ContentHashLength = 64;

    /// <summary>
    /// Opaque message identifier. Never <see cref="Guid.Empty"/> once created through
    /// <see cref="Create"/> or <see cref="Restore"/>; it is never derived from content, recipients
    /// or any transport receipt.
    /// </summary>
    public Guid Id { get; }

    /// <summary>The tenancy scope that owns the message and its sender. Never default.</summary>
    public Scope Scope { get; }

    /// <summary>The validated sender identity; never default and owned by <see cref="Scope"/>.</summary>
    public SenderIdentity Sender { get; }

    /// <summary>The approved template identifier. Never empty or malformed.</summary>
    public string TemplateId { get; }

    /// <summary>The explicit immutable template version; never zero or negative.</summary>
    public int TemplateVersion { get; }

    /// <summary>The immutable variable snapshot, keyed ordinally. Never null and never mutated after creation.</summary>
    public IReadOnlyDictionary<string, string> Variables { get; }

    /// <summary>The recipients in canonical sequence order (0..n-1). Never empty and never mutated.</summary>
    public IReadOnlyList<Recipient> Recipients { get; }

    /// <summary>Lowercase SHA-256 hex digest over the canonical content. Never empty.</summary>
    public string ContentHash { get; }

    /// <summary>The expiry timestamp. Never default and strictly after <see cref="CreatedAt"/>.</summary>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>The explicit creation timestamp. Never default.</summary>
    public DateTimeOffset CreatedAt { get; }

    private Message(
        Guid id,
        Scope scope,
        SenderIdentity sender,
        string templateId,
        int templateVersion,
        IReadOnlyDictionary<string, string> variables,
        IReadOnlyList<Recipient> recipients,
        string contentHash,
        DateTimeOffset expiresAt,
        DateTimeOffset createdAt)
    {
        Id = id;
        Scope = scope;
        Sender = sender;
        TemplateId = templateId;
        TemplateVersion = templateVersion;
        Variables = variables;
        Recipients = recipients;
        ContentHash = contentHash;
        ExpiresAt = expiresAt;
        CreatedAt = createdAt;
    }

    /// <summary>
    /// Creates a message with a fresh opaque id, normalising the recipient order by sequence and
    /// deriving the content hash from the supplied content. The variable dictionary and recipient
    /// list are copied, so later caller mutations cannot change the message.
    /// </summary>
    /// <param name="scope">The owning tenant/app/stream scope.</param>
    /// <param name="sender">The verified-or-unverified sender owned by that scope.</param>
    /// <param name="templateId">The approved template identifier.</param>
    /// <param name="templateVersion">The explicit immutable template version.</param>
    /// <param name="variables">Optional bounded variable snapshot; null means no variables.</param>
    /// <param name="recipients">Non-empty recipients with unique sequences forming 0..n-1.</param>
    /// <param name="expiresAt">Explicit expiry strictly after creation.</param>
    /// <param name="createdAt">Explicit creation timestamp.</param>
    /// <returns>The immutable message.</returns>
    /// <exception cref="ArgumentException">Any argument is default, malformed, out of bounds or inconsistent.</exception>
    public static Message Create(
        Scope scope,
        SenderIdentity sender,
        string templateId,
        int templateVersion,
        IReadOnlyDictionary<string, string>? variables,
        IEnumerable<Recipient> recipients,
        DateTimeOffset expiresAt,
        DateTimeOffset createdAt)
    {
        if (recipients is null)
        {
            throw new ArgumentNullException(nameof(recipients));
        }

        ValidateCommon(scope, sender, templateId, templateVersion, expiresAt, createdAt);

        var variableSnapshot = CopyVariables(variables);
        var recipientList = CopyRecipients(recipients);
        var contentHash = ComputeContentHash(
            scope,
            sender,
            templateId,
            templateVersion,
            variableSnapshot,
            recipientList);

        return new Message(
            Guid.NewGuid(),
            scope,
            sender,
            templateId,
            templateVersion,
            variableSnapshot,
            recipientList,
            contentHash,
            expiresAt,
            createdAt);
    }

    /// <summary>
    /// Rehydrates a persisted message from its explicit opaque id and stored content hash. The hash is
    /// recomputed from the supplied content and must equal the stored digest, so a damaged or swapped
    /// row fails instead of being accepted as the same message.
    /// </summary>
    /// <param name="id">The persisted opaque message identifier.</param>
    /// <param name="scope">The owning tenancy scope.</param>
    /// <param name="sender">The persisted sender identity.</param>
    /// <param name="templateId">The persisted template identifier.</param>
    /// <param name="templateVersion">The persisted template version.</param>
    /// <param name="variables">The persisted variable snapshot.</param>
    /// <param name="recipients">The persisted recipients with their original ids and sequences.</param>
    /// <param name="contentHash">The stored lowercase SHA-256 hex content hash.</param>
    /// <param name="expiresAt">The persisted expiry.</param>
    /// <param name="createdAt">The persisted creation time.</param>
    /// <returns>The rehydrated immutable message.</returns>
    /// <exception cref="ArgumentException">The id, content, hash or timestamps are default, malformed or inconsistent.</exception>
    public static Message Restore(
        Guid id,
        Scope scope,
        SenderIdentity sender,
        string templateId,
        int templateVersion,
        IReadOnlyDictionary<string, string>? variables,
        IEnumerable<Recipient> recipients,
        string contentHash,
        DateTimeOffset expiresAt,
        DateTimeOffset createdAt)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A message requires a non-empty opaque identifier.", nameof(id));
        }

        if (recipients is null)
        {
            throw new ArgumentNullException(nameof(recipients));
        }

        if (contentHash is null)
        {
            throw new ArgumentNullException(nameof(contentHash));
        }

        ValidateCommon(scope, sender, templateId, templateVersion, expiresAt, createdAt);

        if (contentHash.Length != ContentHashLength || !contentHash.All(IsHexLower))
        {
            throw new ArgumentException(
                $"Content hash must be {ContentHashLength} lowercase hexadecimal characters.",
                nameof(contentHash));
        }

        var variableSnapshot = CopyVariables(variables);
        var recipientList = CopyRecipients(recipients);

        var computed = ComputeContentHash(
            scope,
            sender,
            templateId,
            templateVersion,
            variableSnapshot,
            recipientList);

        if (!string.Equals(computed, contentHash, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The supplied content hash does not match the supplied message content.",
                nameof(contentHash));
        }

        return new Message(
            id,
            scope,
            sender,
            templateId,
            templateVersion,
            variableSnapshot,
            recipientList,
            contentHash,
            expiresAt,
            createdAt);
    }

    /// <summary>
    /// Computes the lowercase SHA-256 hex digest of the canonical message content. The digest covers
    /// the scope, sender identity, template and version, the ordinal-sorted variables, and the
    /// recipients in sequence order with their addresses; generated recipient ids are intentionally
    /// excluded so identical content hashes equally regardless of id allocation.
    /// </summary>
    /// <param name="scope">The owning tenancy scope.</param>
    /// <param name="sender">The sender identity.</param>
    /// <param name="templateId">The template identifier.</param>
    /// <param name="templateVersion">The explicit template version.</param>
    /// <param name="variables">The variable snapshot.</param>
    /// <param name="recipients">The recipients; they are ordered by sequence for hashing.</param>
    /// <returns>The 64-character lowercase hexadecimal content hash.</returns>
    public static string ComputeContentHash(
        Scope scope,
        SenderIdentity sender,
        string templateId,
        int templateVersion,
        IReadOnlyDictionary<string, string> variables,
        IEnumerable<Recipient> recipients)
    {
        if (variables is null)
        {
            throw new ArgumentNullException(nameof(variables));
        }

        if (recipients is null)
        {
            throw new ArgumentNullException(nameof(recipients));
        }

        var ordered = recipients
            .Select(recipient => recipient ?? throw new ArgumentException(
                "Recipients must not contain null entries.", nameof(recipients)))
            .OrderBy(recipient => recipient.Sequence)
            .ToList();
        var builder = new StringBuilder();

        builder.Append("mlr-message-v1\n");
        builder.Append("scope\t").Append(scope.Tenant.Value).Append('\t')
            .Append(scope.App.Value).Append('\t').Append(scope.Stream.Value).Append('\n');
        builder.Append("sender\t")
            .Append(sender.Verification).Append('\t').Append(sender.VerificationMethod).Append('\n');
        builder.Append("template\t").Append(templateId).Append('\t')
            .Append(templateVersion.ToString(CultureInfo.InvariantCulture)).Append('\n');
        builder.Append("variables\t").Append(variables.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

        foreach (KeyValuePair<string, string> pair in variables.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            builder.Append("key\t").Append(Frame(pair.Key)).Append('\n');
            builder.Append("value\t").Append(Frame(pair.Value)).Append('\n');
        }

        builder.Append("recipients\t").Append(ordered.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

        foreach (Recipient recipient in ordered)
        {
            builder.Append("recipient\t").Append(recipient.Sequence.ToString(CultureInfo.InvariantCulture))
                .Append('\t').Append(Frame(recipient.Address)).Append('\n');
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    /// <summary>True when the message has reached or passed its expiry.</summary>
    public bool IsExpiredAt(DateTimeOffset now) => now >= ExpiresAt;

    /// <summary>Returns the opaque id, scope and content hash in canonical form.</summary>
    public override string ToString() =>
        $"{Id}: {Scope} {TemplateId}v{TemplateVersion} hash={ContentHash}";

    private static void ValidateCommon(
        Scope scope,
        SenderIdentity sender,
        string templateId,
        int templateVersion,
        DateTimeOffset expiresAt,
        DateTimeOffset createdAt)
    {
        if (scope.Equals(default(Scope)))
        {
            throw new ArgumentException("A message requires a valid tenancy scope.", nameof(scope));
        }

        if (sender.Equals(default(SenderIdentity)))
        {
            throw new ArgumentException(
                "A message requires an explicit sender identity; the default identity is not allowed.",
                nameof(sender));
        }

        if (!sender.Scope.Equals(scope))
        {
            throw new ArgumentException(
                "The sender identity must be owned by the message scope.",
                nameof(sender));
        }

        IdentifierRules.RequireValid(templateId, "TemplateId");

        if (templateVersion <= 0)
        {
            throw new ArgumentException("A template version must be positive.", nameof(templateVersion));
        }

        if (createdAt == default)
        {
            throw new ArgumentException(
                "A message requires an explicit creation timestamp; the default timestamp is not allowed.",
                nameof(createdAt));
        }

        if (expiresAt == default)
        {
            throw new ArgumentException(
                "A message requires an explicit expiry timestamp; the default timestamp is not allowed.",
                nameof(expiresAt));
        }

        if (expiresAt <= createdAt)
        {
            throw new ArgumentException(
                "A message expiry must be strictly after its creation timestamp.",
                nameof(expiresAt));
        }
    }

    private static IReadOnlyDictionary<string, string> CopyVariables(
        IReadOnlyDictionary<string, string>? variables)
    {
        if (variables is null || variables.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        if (variables.Count > MaxVariables)
        {
            throw new ArgumentException($"A message may carry at most {MaxVariables} variables.", nameof(variables));
        }

        var snapshot = new Dictionary<string, string>(variables.Count, StringComparer.Ordinal);

        foreach (KeyValuePair<string, string> pair in variables)
        {
            if (pair.Key is null)
            {
                throw new ArgumentException("Variable names must not be null.", nameof(variables));
            }

            IdentifierRules.RequireValid(pair.Key, nameof(variables));

            if (pair.Value is null)
            {
                throw new ArgumentException("Variable values must not be null.", nameof(variables));
            }

            if (pair.Value.Length > MaxVariableValueLength)
            {
                throw new ArgumentException(
                    $"A variable value must not exceed {MaxVariableValueLength} characters.",
                    nameof(variables));
            }

            snapshot[pair.Key] = pair.Value;
        }

        return snapshot;
    }

    private static IReadOnlyList<Recipient> CopyRecipients(IEnumerable<Recipient> recipients)
    {
        var materialized = recipients.ToList();

        if (materialized.Count == 0)
        {
            throw new ArgumentException("A message must contain at least one recipient.", nameof(recipients));
        }

        if (materialized.Count > MaxRecipients)
        {
            throw new ArgumentException($"A message may contain at most {MaxRecipients} recipients.", nameof(recipients));
        }

        for (int index = 0; index < materialized.Count; index++)
        {
            if (materialized[index] is null)
            {
                throw new ArgumentException($"Recipient at index {index} must not be null.", nameof(recipients));
            }
        }

        var ordered = materialized.OrderBy(recipient => recipient.Sequence).ToList();

        for (int index = 0; index < ordered.Count; index++)
        {
            if (ordered[index].Sequence != index)
            {
                throw new ArgumentException(
                    "Recipient sequences must be unique and form the contiguous range 0..n-1.",
                    nameof(recipients));
            }
        }

        return ordered;
    }

    private static bool IsHexLower(char value) =>
        (value >= '0' && value <= '9') || (value >= 'a' && value <= 'f');

    /// <summary>Length-prefixed frame so concatenated values cannot become ambiguous.</summary>
    private static string Frame(string value) =>
        value.Length.ToString(CultureInfo.InvariantCulture) + ":" + value;
}