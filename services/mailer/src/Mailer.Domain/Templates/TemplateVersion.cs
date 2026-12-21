using System;
using System.Security.Cryptography;
using System.Text;
using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Templates;

/// <summary>
/// The lifecycle state of one template version. A version is drafted and then published once; a
/// published version is immutable and cannot be re-published or edited, so any wording change is
/// a new version with a new content hash.
/// </summary>
public enum TemplateVersionState
{
    /// <summary>The version is an unpublished draft; its content and hash are already fixed but it is not usable for sending.</summary>
    Draft,

    /// <summary>The version was approved in its own scope and is immutable.</summary>
    Published,
}

/// <summary>
/// An immutable template version: one logical template, one positive version number, the exact
/// template content and the SHA-256 hash of that content (UTF-8, lowercase hex), its lifecycle
/// state, and - only when published - the explicit approver and the scope that approved it.
/// Construction is the only way to set a part, content changes produce a new version, and a
/// published version cannot be modified or republished, so a draft edit never changes the
/// published version or its hash.
/// </summary>
public sealed class TemplateVersion
{
    /// <summary>Maximum accepted template content size in UTF-8 bytes (1 MiB).</summary>
    public const int MaxContentBytes = 1024 * 1024;

    /// <summary>Maximum accepted version number; keeps version ordering bounded and finite.</summary>
    public const int MaxVersion = 1_000_000;

    /// <summary>The owning logical template; never default once created through <see cref="CreateDraft"/>.</summary>
    public TemplateDefinition Template { get; }

    /// <summary>The positive version number within this template. Never default once created through <see cref="CreateDraft"/>.</summary>
    public int Version { get; }

    /// <summary>The exact template content. Never null, empty or over <see cref="MaxContentBytes"/> once created.</summary>
    public string Content { get; }

    /// <summary>The SHA-256 hash of <see cref="Content"/> as lowercase hexadecimal; derived, never supplied.</summary>
    public string ContentHash { get; }

    /// <summary>The lifecycle state. Never unknown once created.</summary>
    public TemplateVersionState State { get; }

    /// <summary>The approver identity or role, null only for a draft; never empty once published.</summary>
    public string? ApprovedBy { get; }

    /// <summary>The scope that approved the version, equal to the owning scope once published; null for a draft.</summary>
    public Scope? ApprovedScope { get; }

    /// <summary>Explicit creation timestamp; never the default value once created.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>Explicit publication timestamp; null for a draft.</summary>
    public DateTimeOffset? PublishedAt { get; }

    /// <summary>True while the version is an unpublished draft.</summary>
    public bool IsDraft => State == TemplateVersionState.Draft;

    /// <summary>True while the version is published and immutable.</summary>
    public bool IsPublished => State == TemplateVersionState.Published;

    private TemplateVersion(
        TemplateDefinition template,
        int version,
        string content,
        string contentHash,
        TemplateVersionState state,
        string? approvedBy,
        Scope? approvedScope,
        DateTimeOffset createdAt,
        DateTimeOffset? publishedAt)
    {
        Template = template;
        Version = version;
        Content = content;
        ContentHash = contentHash;
        State = state;
        ApprovedBy = approvedBy;
        ApprovedScope = approvedScope;
        CreatedAt = createdAt;
        PublishedAt = publishedAt;
    }

    /// <summary>
    /// Creates an unpublished draft version. The content hash is computed from the content, so a
    /// caller cannot claim a hash that does not match the body. The version is not usable for
    /// sending until it is published with an explicit approver and scope.
    /// </summary>
    /// <param name="template">The owning logical template.</param>
    /// <param name="version">The positive version number within that template.</param>
    /// <param name="content">The exact template content; non-empty and at most <see cref="MaxContentBytes"/> UTF-8 bytes.</param>
    /// <param name="createdAt">The explicit creation timestamp.</param>
    /// <returns>The immutable draft version.</returns>
    /// <exception cref="ArgumentNullException">The template, content or version part is null.</exception>
    /// <exception cref="ArgumentException">The version is zero, negative or over the maximum; the content is empty or too large; the template is default; the timestamp is default.</exception>
    public static TemplateVersion CreateDraft(
        TemplateDefinition template,
        int version,
        string content,
        DateTimeOffset createdAt)
    {
        if (template is null)
        {
            throw new ArgumentNullException(nameof(template));
        }

        if (template.Scope.Equals(default(Scope)))
        {
            throw new ArgumentException(
                "A template version requires a valid owning scope; the default scope is not allowed.",
                nameof(template));
        }

        if (version < 1 || version > MaxVersion)
        {
            throw new ArgumentOutOfRangeException(
                nameof(version),
                version,
                $"Version must be between 1 and {MaxVersion}.");
        }

        if (content is null)
        {
            throw new ArgumentNullException(nameof(content));
        }

        if (content.Length == 0)
        {
            throw new ArgumentException("Template content must not be empty.", nameof(content));
        }

        if (Encoding.UTF8.GetByteCount(content) > MaxContentBytes)
        {
            throw new ArgumentException(
                $"Template content must not exceed {MaxContentBytes} bytes (UTF-8).",
                nameof(content));
        }

        if (createdAt == default)
        {
            throw new ArgumentException(
                "A template version requires an explicit creation timestamp; the default timestamp is not allowed.",
                nameof(createdAt));
        }

        return new TemplateVersion(
            template,
            version,
            content,
            ComputeContentHash(content),
            TemplateVersionState.Draft,
            approvedBy: null,
            approvedScope: null,
            createdAt,
            publishedAt: null);
    }

    /// <summary>
    /// Publishes a draft by returning a new immutable version with the same template, version,
    /// content and content hash, plus the explicit approver and the scope that approved it. The
    /// original draft is left untouched and unchanged, so publishing never rewrites a published
    /// version. The approval scope must equal the template's owning scope, which is what keeps a
    /// version from being approved under another tenant or app/stream.
    /// </summary>
    /// <param name="draft">The draft to publish; must be a draft, not already published.</param>
    /// <param name="approvedBy">The explicit approver identity or role; non-empty and bounded.</param>
    /// <param name="approvedScope">The scope that approved the version; must equal the owning scope.</param>
    /// <param name="publishedAt">The explicit publication timestamp.</param>
    /// <returns>A new published version; the draft is unchanged.</returns>
    /// <exception cref="ArgumentNullException">The draft, approver or approval scope is null.</exception>
    /// <exception cref="ArgumentException">The approver is empty or over-long, the approval scope is not the owning scope, or the timestamp is default.</exception>
    /// <exception cref="InvalidOperationException">The version is not a draft.</exception>
    public static TemplateVersion Publish(
        TemplateVersion draft,
        string approvedBy,
                Scope? approvedScope,
                DateTimeOffset publishedAt)
            {
        if (draft is null)
        {
            throw new ArgumentNullException(nameof(draft));
        }

        if (draft.State != TemplateVersionState.Draft)
        {
            throw new InvalidOperationException(
                "Only a draft template version can be published; a published version is immutable and must not be republished.");
        }

        if (approvedBy is null)
        {
            throw new ArgumentNullException(nameof(approvedBy));
        }

        if (string.IsNullOrWhiteSpace(approvedBy))
        {
            throw new ArgumentException(
                "Publishing requires an explicit approver identity or role.",
                nameof(approvedBy));
        }

        if (approvedBy.Length > TemplateDefinition.MaxIdLength)
        {
            throw new ArgumentException(
                $"Approver must not exceed {TemplateDefinition.MaxIdLength} characters.",
                nameof(approvedBy));
        }

        if (approvedScope is null)
        {
            throw new ArgumentNullException(nameof(approvedScope));
        }

        if (!approvedScope.Equals(draft.Template.Scope))
        {
            throw new ArgumentException(
                "The approval scope must be the scope that owns the template; a cross-scope approval cannot publish a version.",
                nameof(approvedScope));
        }

        if (publishedAt == default)
        {
            throw new ArgumentException(
                "Publishing requires an explicit publication timestamp; the default timestamp is not allowed.",
                nameof(publishedAt));
        }

        return new TemplateVersion(
            draft.Template,
            draft.Version,
            draft.Content,
            draft.ContentHash,
            TemplateVersionState.Published,
            approvedBy,
            approvedScope,
            draft.CreatedAt,
            publishedAt);
    }

    /// <summary>
    /// Tries to create a draft without throwing.
    /// </summary>
    /// <param name="template">The candidate owning template.</param>
    /// <param name="version">The candidate version number.</param>
    /// <param name="content">The candidate content.</param>
    /// <param name="createdAt">The candidate creation timestamp.</param>
    /// <param name="draft">The created draft when valid; otherwise <see cref="null"/>.</param>
    /// <returns>True when every part is valid.</returns>
    public static bool TryCreateDraft(
        TemplateDefinition template,
        int version,
        string? content,
        DateTimeOffset createdAt,
        out TemplateVersion? draft)
    {
        draft = null;
        try
        {
            draft = CreateDraft(template, version, content!, createdAt);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Tries to publish a draft without throwing.
    /// </summary>
    /// <param name="draft">The candidate draft.</param>
    /// <param name="approvedBy">The candidate approver identity or role.</param>
    /// <param name="approvedScope">The candidate approving scope.</param>
    /// <param name="publishedAt">The candidate publication timestamp.</param>
    /// <param name="published">The published version when valid; otherwise <see cref="null"/>.</param>
    /// <returns>True when the draft can be published with those parts.</returns>
    public static bool TryPublish(
        TemplateVersion draft,
        string? approvedBy,
        Scope? approvedScope,
        DateTimeOffset publishedAt,
        out TemplateVersion? published)
    {
        published = null;
        try
        {
            published = Publish(draft, approvedBy!, approvedScope, publishedAt);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Computes the content hash: SHA-256 over the UTF-8 bytes of the content, lowercase
    /// hexadecimal (64 characters). This is the only source of <see cref="TemplateVersion.ContentHash"/>.
    /// </summary>
    /// <param name="content">The exact template content.</param>
    /// <returns>The lowercase SHA-256 hash.</returns>
    /// <exception cref="ArgumentNullException">The content is null.</exception>
    public static string ComputeContentHash(string content)
    {
        if (content is null)
        {
            throw new ArgumentNullException(nameof(content));
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Structural equality over the immutable business parts (template, version, content, hash,
    /// state, approver and approval scope). Creation and publication timestamps are audit metadata
    /// and are excluded, so the same version represented at different times is still equal.
    /// </summary>
    public bool Equals(TemplateVersion? other) =>
        other is not null
        && Template == other.Template
        && Version == other.Version
        && string.Equals(Content, other.Content, StringComparison.Ordinal)
        && string.Equals(ContentHash, other.ContentHash, StringComparison.Ordinal)
        && State == other.State
        && string.Equals(ApprovedBy, other.ApprovedBy, StringComparison.Ordinal)
        && ApprovedScope == other.ApprovedScope;

    /// <summary>Structural equality against any object; non-version values are never equal.</summary>
    public override bool Equals(object? obj) => Equals(obj as TemplateVersion);

    /// <summary>Hash code over the business parts so equal versions hash equally.</summary>
    public override int GetHashCode() =>
        HashCode.Combine(
            Template,
            Version,
            ContentHash,
            State,
            ApprovedBy,
            ApprovedScope);

    /// <summary>Compares two versions by every business part.</summary>
    public static bool operator ==(TemplateVersion? left, TemplateVersion? right) => Equals(left, right);

    /// <summary>Compares two versions by every business part.</summary>
    public static bool operator !=(TemplateVersion? left, TemplateVersion? right) => !Equals(left, right);

    /// <summary>
    /// Canonical log form: template id, version, state and content hash. The hash is safe to log;
    /// no content or recipient data is included.
    /// </summary>
    public override string ToString() =>
        $"{Template.TemplateId} v{Version} ({State}) {ContentHash}";
}