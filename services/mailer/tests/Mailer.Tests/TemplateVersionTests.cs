using System;
using System.Linq;
using System.Reflection;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Templates;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for the immutable template version model (MLR-0065). Local fixture only: no
/// database, transport, recipient or real template content is used. Every assertion pins one
/// rule: a version pins its logical template, scope, version number, exact content and the
/// SHA-256 hash of that content; a draft is unpublished; publishing requires an explicit approver
/// and the owning scope and returns a new published instance without rewriting the draft; and a
/// published version is immutable, so an edited draft is a new version that never changes the
/// published version or its hash.
/// </summary>
public sealed class TemplateVersionTests
{
    private const string TemplateId = "welcome_email";
    private const string SecondTemplateId = "reminder_email";
    private const string Approver = "billing-owner";
    private const string Content = "Hello {{Name}}, this is the welcome message.";
    private const string EditedContent = "Hello {{Name}}, this is the updated welcome message.";

    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 21, 3, 15, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset PublishedAt = new(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);

    private static Scope TenantScope() => Scope.Create(
        TenantId.Create("tenant_local_fixture"),
        AppId.Create("app_local_fixture"),
        StreamId.Create("stream_local_fixture"));

    private static Scope OtherScope() => Scope.Create(
        TenantId.Create("tenant_local_fixture_other"),
        AppId.Create("app_local_fixture"),
        StreamId.Create("stream_local_fixture"));

    private static TemplateDefinition Definition(string? templateId = null) =>
        TemplateDefinition.Create(templateId ?? TemplateId, TenantScope(), CreatedAt);

    private static TemplateVersion Draft(int version = 1, string? content = null, DateTimeOffset? createdAt = null) =>
        TemplateVersion.CreateDraft(
            Definition(),
            version,
            content ?? Content,
            createdAt ?? CreatedAt);

    private static TemplateVersion Published(int version = 1, string? content = null, string? approver = null) =>
        TemplateVersion.Publish(
            Draft(version, content),
            approver ?? Approver,
            TenantScope(),
            PublishedAt);

    private static void AssertAllPublicMembersAreImmutable(Type type)
    {
        Assert.True(type.IsSealed, $"{type.Name} must be sealed.");
        Assert.True(
            type.GetConstructors(BindingFlags.Public).Length == 0,
            $"{type.Name} must have no public constructor.");

        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.NotEmpty(properties);
        foreach (var property in properties)
        {
            Assert.True(property.CanRead, $"{type.Name}.{property.Name} must be readable.");
            Assert.False(property.CanWrite, $"{type.Name}.{property.Name} must not be writable.");
            Assert.True(property.SetMethod is null, $"{type.Name}.{property.Name} must have no setter.");
        }
    }

    [Fact]
    public void CreateDraft_ComputesContentHash_FromContent()
    {
        var draft = Draft();

        Assert.Equal(TemplateVersion.ComputeContentHash(Content), draft.ContentHash);
        Assert.Equal(64, draft.ContentHash.Length);
        Assert.Matches("^[0-9a-f]{64}$", draft.ContentHash);
    }

    [Fact]
    public void ComputeContentHash_MatchesKnownSha256Vector()
    {
        // SHA-256("hello world") = b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9
        Assert.Equal(
            "b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9",
            TemplateVersion.ComputeContentHash("hello world"));
    }

    [Fact]
    public void ComputeContentHash_IsLowercaseHex_AndDiffersForDifferentContent()
    {
        var hash = TemplateVersion.ComputeContentHash(Content);

        Assert.Matches("^[0-9a-f]{64}$", hash);
        Assert.NotEqual(hash, TemplateVersion.ComputeContentHash(EditedContent));
        Assert.NotEqual(hash, TemplateVersion.ComputeContentHash(string.Empty));
    }

    [Fact]
    public void CreateDraft_IsDraft_WithNoApproval_AndNoPublication()
    {
        var draft = Draft();

        Assert.Equal(TemplateVersionState.Draft, draft.State);
        Assert.True(draft.IsDraft);
        Assert.False(draft.IsPublished);
        Assert.Null(draft.ApprovedBy);
        Assert.Null(draft.ApprovedScope);
        Assert.Null(draft.PublishedAt);
        Assert.Equal(CreatedAt, draft.CreatedAt);
        Assert.Equal(1, draft.Version);
        Assert.Equal(Definition(), draft.Template);
        Assert.Equal(TemplateId, draft.Template.TemplateId);
        Assert.Equal(TenantScope(), draft.Template.Scope);
        Assert.Equal(Content, draft.Content);
    }

    [Fact]
    public void CreateDraft_HashIsContentDriven_NotVersionDriven()
    {
        var first = Draft(1);
        var sameTextSecondVersion = Draft(2);
        var editedThirdVersion = Draft(3, EditedContent);

        Assert.Equal(first.ContentHash, sameTextSecondVersion.ContentHash);
        Assert.NotEqual(first.Version, sameTextSecondVersion.Version);
        Assert.NotEqual(first, sameTextSecondVersion);
        Assert.NotEqual(first.ContentHash, editedThirdVersion.ContentHash);
        Assert.NotEqual(first.Content, editedThirdVersion.Content);
    }

    [Fact]
    public void Publish_KeepsTemplateVersionContentAndHash_AndRecordsApprover()
    {
        var draft = Draft(2);
        var published = TemplateVersion.Publish(draft, Approver, TenantScope(), PublishedAt);

        Assert.Equal(TemplateVersionState.Published, published.State);
        Assert.True(published.IsPublished);
        Assert.False(published.IsDraft);
        Assert.Equal(Approver, published.ApprovedBy);
        Assert.Equal(TenantScope(), published.ApprovedScope);
        Assert.Equal(PublishedAt, published.PublishedAt);
        Assert.Equal(CreatedAt, published.CreatedAt);
        Assert.Equal(2, published.Version);
        Assert.Equal(Definition(), published.Template);
        Assert.Equal(draft.Content, published.Content);
        Assert.Equal(draft.ContentHash, published.ContentHash);
        Assert.Equal(TemplateVersion.ComputeContentHash(draft.Content), published.ContentHash);
    }

    [Fact]
    public void Publish_LeavesDraftUnchanged_AndReturnsNewInstance()
    {
        var draft = Draft(1);
        var published = TemplateVersion.Publish(draft, Approver, TenantScope(), PublishedAt);

        Assert.NotSame(draft, published);
        Assert.Equal(TemplateVersionState.Draft, draft.State);
        Assert.Null(draft.ApprovedBy);
        Assert.Null(draft.ApprovedScope);
        Assert.Null(draft.PublishedAt);
        Assert.Equal(CreatedAt, draft.CreatedAt);
        Assert.Equal(draft.Content, published.Content);
        Assert.Equal(draft.ContentHash, published.ContentHash);
        Assert.NotEqual(draft, published);
    }

    [Fact]
    public void Publish_RequiresExplicitApprover()
    {
        var draft = Draft();

        Assert.Throws<ArgumentNullException>(() => TemplateVersion.Publish(draft, null!, TenantScope(), PublishedAt));
        Assert.Throws<ArgumentException>(() => TemplateVersion.Publish(draft, string.Empty, TenantScope(), PublishedAt));
        Assert.Throws<ArgumentException>(() => TemplateVersion.Publish(draft, "   ", TenantScope(), PublishedAt));
        Assert.Throws<ArgumentException>(() => TemplateVersion.Publish(draft, new string('x', TemplateDefinition.MaxIdLength + 1), TenantScope(), PublishedAt));

        Assert.Equal(TemplateVersionState.Draft, draft.State);
    }

    [Fact]
    public void Publish_RequiresApprovalScopeEqualToOwningScope()
    {
        var draft = Draft();

        Assert.Throws<ArgumentException>(
            () => TemplateVersion.Publish(draft, Approver, OtherScope(), PublishedAt));
        Assert.Throws<ArgumentNullException>(
            () => TemplateVersion.Publish(draft, Approver, null!, PublishedAt));
        Assert.Throws<ArgumentException>(
            () => TemplateVersion.Publish(draft, Approver, default(Scope), PublishedAt));

        Assert.Equal(TemplateVersionState.Draft, draft.State);
        Assert.Null(draft.ApprovedScope);
    }

    [Fact]
    public void Publish_RejectsAlreadyPublishedVersion()
    {
        var draft = Draft(1);
        var first = TemplateVersion.Publish(draft, Approver, TenantScope(), PublishedAt);
        var secondApprovedAt = PublishedAt.AddMinutes(1);

        Assert.Throws<InvalidOperationException>(
            () => TemplateVersion.Publish(first, "other-approver", TenantScope(), secondApprovedAt));

        // A second approval would be a new version only as a new draft/version, never an in-place rewrite.
        Assert.Equal(Approver, first.ApprovedBy);
        Assert.Equal(PublishedAt, first.PublishedAt);
        Assert.Equal(1, first.Version);
        Assert.Equal(Content, first.Content);
    }

    [Fact]
    public void TryPublish_AcceptsValidDraft_AndRejectsInvalidParts()
    {
        var draft = Draft(1);

        Assert.True(TemplateVersion.TryPublish(draft, Approver, TenantScope(), PublishedAt, out var published));
        Assert.NotNull(published);
        Assert.Equal(TemplateVersionState.Published, published!.State);
        Assert.Equal(Approver, published.ApprovedBy);
        Assert.Equal(TemplateVersionState.Draft, draft.State);

        Assert.False(TemplateVersion.TryPublish(draft, null, TenantScope(), PublishedAt, out _));
        Assert.False(TemplateVersion.TryPublish(draft, Approver, OtherScope(), PublishedAt, out _));
        Assert.False(TemplateVersion.TryPublish(null!, Approver, TenantScope(), PublishedAt, out _));
        Assert.False(TemplateVersion.TryPublish(published, Approver, TenantScope(), PublishedAt, out _));
    }

    [Fact]
    public void TryCreateDraft_AcceptsValidInput_AndRejectsInvalidInput()
    {
        Assert.True(TemplateVersion.TryCreateDraft(Definition(), 1, Content, CreatedAt, out var draft));
        Assert.NotNull(draft);
        Assert.Equal(Content, draft!.Content);
        Assert.Equal(CreatedAt, draft.CreatedAt);

        Assert.False(TemplateVersion.TryCreateDraft(Definition(), 0, Content, CreatedAt, out _));
        Assert.False(TemplateVersion.TryCreateDraft(Definition(), TemplateVersion.MaxVersion + 1, Content, CreatedAt, out _));
        Assert.False(TemplateVersion.TryCreateDraft(Definition(), 1, string.Empty, CreatedAt, out _));
        Assert.False(TemplateVersion.TryCreateDraft(Definition(), 1, null, CreatedAt, out _));
        Assert.False(TemplateVersion.TryCreateDraft(null!, 1, Content, CreatedAt, out _));
        Assert.False(TemplateVersion.TryCreateDraft(Definition(), 1, Content, default, out _));
    }

    [Fact]
    public void CreateDraft_RejectsInvalidVersion_AndTimestamp_AndEmptyContent()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Draft(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Draft(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Draft(TemplateVersion.MaxVersion + 1));
        Assert.Throws<ArgumentException>(() => Draft(createdAt: default(DateTimeOffset)));
        Assert.Throws<ArgumentException>(() => TemplateVersion.CreateDraft(Definition(), 1, string.Empty, CreatedAt));
        Assert.Throws<ArgumentNullException>(() => TemplateVersion.CreateDraft(Definition(), 1, null!, CreatedAt));
        Assert.Throws<ArgumentNullException>(() => TemplateVersion.CreateDraft(null!, 1, Content, CreatedAt));
    }

    [Fact]
    public void CreateDraft_RejectsContentOverMaxBytes()
    {
        var oversized = new string('a', TemplateVersion.MaxContentBytes + 1);

        Assert.Throws<ArgumentException>(() => Draft(content: oversized));
        Assert.False(TemplateVersion.TryCreateDraft(Definition(), 1, oversized, CreatedAt, out _));
    }

    [Fact]
    public void EditedDraft_IsANewVersion_ThatNeverChangesThePublishedVersionOrHash()
    {
        var published = Published(1);
        var editedDraft = TemplateVersion.CreateDraft(Definition(), 2, EditedContent, CreatedAt);

        Assert.Equal(2, editedDraft.Version);
        Assert.NotEqual(published.Content, editedDraft.Content);
        Assert.NotEqual(published.ContentHash, editedDraft.ContentHash);
        Assert.Equal(TemplateVersion.ComputeContentHash(EditedContent), editedDraft.ContentHash);

        // The published version is untouched: same instance parts, same hash, still published.
        Assert.Equal(1, published.Version);
        Assert.Equal(Content, published.Content);
        Assert.Equal(TemplateVersion.ComputeContentHash(Content), published.ContentHash);
        Assert.Equal(TemplateVersionState.Published, published.State);
        Assert.Equal(Approver, published.ApprovedBy);
        Assert.Equal(PublishedAt, published.PublishedAt);
        Assert.NotEqual(published, editedDraft);
    }

    [Fact]
    public void PublishedVersion_IsImmutable_AndHasNoPublicMutators()
    {
        var published = Published(1);
        var snapshot = (
            Version: published.Version,
            Content: published.Content,
            Hash: published.ContentHash,
            State: published.State,
            Approver: published.ApprovedBy,
            ApprovedScope: published.ApprovedScope,
            CreatedAt: published.CreatedAt,
            PublishedAt: published.PublishedAt);

        AssertAllPublicMembersAreImmutable(typeof(TemplateVersion));

        // Re-reading the same instance returns the same immutable parts.
        Assert.Equal(snapshot.Version, published.Version);
        Assert.Equal(snapshot.Content, published.Content);
        Assert.Equal(snapshot.Hash, published.ContentHash);
        Assert.Equal(snapshot.State, published.State);
        Assert.Equal(snapshot.Approver, published.ApprovedBy);
        Assert.Equal(snapshot.ApprovedScope, published.ApprovedScope);
        Assert.Equal(snapshot.CreatedAt, published.CreatedAt);
        Assert.Equal(snapshot.PublishedAt, published.PublishedAt);
        Assert.Equal(published, TemplateVersion.Publish(Draft(1), Approver, TenantScope(), PublishedAt));
    }

    [Fact]
    public void TemplateDefinition_IsImmutable_AndRequiresValidIdAndScope()
    {
        AssertAllPublicMembersAreImmutable(typeof(TemplateDefinition));

        var definition = Definition();
        Assert.Equal(TemplateId, definition.TemplateId);
        Assert.Equal(TenantScope(), definition.Scope);
        Assert.Equal(CreatedAt, definition.CreatedAt);
        Assert.Equal(definition, TemplateDefinition.Create(TemplateId, TenantScope(), CreatedAt.AddDays(1)));

        Assert.NotEqual(definition, TemplateDefinition.Create(SecondTemplateId, TenantScope(), CreatedAt));
        Assert.NotEqual(definition, TemplateDefinition.Create(TemplateId, OtherScope(), CreatedAt));

        Assert.False(TemplateDefinition.TryCreate(string.Empty, TenantScope(), CreatedAt, out _));
        Assert.False(TemplateDefinition.TryCreate(null, TenantScope(), CreatedAt, out _));
        Assert.False(TemplateDefinition.TryCreate(".leading_dot", TenantScope(), CreatedAt, out _));
        Assert.False(TemplateDefinition.TryCreate("has space", TenantScope(), CreatedAt, out _));
        Assert.False(TemplateDefinition.TryCreate("bad/char", TenantScope(), CreatedAt, out _));
        Assert.False(TemplateDefinition.TryCreate(new string('a', TemplateDefinition.MaxIdLength + 1), TenantScope(), CreatedAt, out _));
        Assert.False(TemplateDefinition.TryCreate(TemplateId, default(Scope), CreatedAt, out _));
        Assert.False(TemplateDefinition.TryCreate(TemplateId, TenantScope(), default, out _));
        Assert.True(TemplateDefinition.TryCreate(TemplateId, TenantScope(), CreatedAt, out var valid));
        Assert.NotNull(valid);
        Assert.Equal(definition, valid);
    }

    [Fact]
    public void VersionNumbers_AreDistinctWithinOneTemplate()
    {
        var versions = Enumerable.Range(1, 5)
            .Select(version => Draft(version))
            .ToArray();

        Assert.Equal(5, versions.Select(version => version.Version).Distinct().Count());
        Assert.Equal(5, versions.Distinct().Count());
        Assert.All(versions, version => Assert.Equal(TemplateVersion.ComputeContentHash(Content), version.ContentHash));
        Assert.Equal(
            versions.OrderBy(version => version.Version).Select(version => version.Version),
            versions.Select(version => version.Version));
    }
}