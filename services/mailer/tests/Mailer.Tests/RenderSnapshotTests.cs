using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Mailer.Application.Templates;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Templates;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for pinning the immutable render snapshot (MLR-0069). Local fixture only: no
/// database, transport, recipient or real template content is used. Every assertion pins one rule -
/// both forms and their hashes are frozen, the first render wins, a retry with the original pin
/// returns the same instance after a newer version exists, and a different input renders anew
/// while a failed render is never cached.
/// </summary>
public sealed class RenderSnapshotTests
{
    private const string TemplateId = "welcome_email";

    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 21, 3, 15, 0, TimeSpan.Zero);

    private static Scope TenantScope() => Scope.Create(
        TenantId.Create("tenant_local_fixture"),
        AppId.Create("app_local_fixture"),
        StreamId.Create("stream_local_fixture"));

    private static TemplateVersion Draft(int version, string content, out TemplateDefinition definition)
    {
        definition = TemplateDefinition.Create(TemplateId, TenantScope(), CreatedAt);
        return TemplateVersion.CreateDraft(definition, version, content, CreatedAt);
    }

    private static TemplateVersion Published(int version, string content, out TemplateDefinition definition)
    {
        TemplateVersion draft = Draft(version, content, out definition);
        return TemplateVersion.Publish(draft, "fixture-approver", TenantScope(), CreatedAt.AddMinutes(1));
    }

    private static TemplateVariableSchema Schema() => TemplateVariableSchema.Create(new[]
    {
        TemplateVariableDefinition.Create("Name", TemplateVariableType.String, true, 64),
        TemplateVariableDefinition.Create("Code", TemplateVariableType.String, false, 32),
        TemplateVariableDefinition.Create("Total", TemplateVariableType.Number, true, 32),
        TemplateVariableDefinition.Create("Active", TemplateVariableType.Boolean, true, 8),
        TemplateVariableDefinition.Create("At", TemplateVariableType.DateTime, true, 64),
    });

    private static Dictionary<string, string> Values() => new(StringComparer.Ordinal)
    {
        ["Name"] = "Ada",
        ["Total"] = "12.50",
        ["Active"] = "false",
        ["At"] = "2026-12-21T03:15:00Z",
    };

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed class CountingRenderer : ITemplateRenderer
    {
        public int PlainCalls { get; private set; }

        public int HtmlCalls { get; private set; }

        public string RenderPlain(
            TemplateVersion version,
            TemplateVariableSchema schema,
            IReadOnlyDictionary<string, string> variables)
        {
            PlainCalls++;
            return SafeTemplateRenderer.RenderPlain(version, schema, variables);
        }

        public string RenderHtml(
            TemplateVersion version,
            TemplateVariableSchema schema,
            IReadOnlyDictionary<string, string> variables)
        {
            HtmlCalls++;
            return SafeTemplateRenderer.RenderHtml(version, schema, variables);
        }
    }

    [Fact]
    public void Render_FreezesBothFormsTheirBytesHashesAndTemplateVersion()
    {
        TemplateVersion template = Published(
            1,
            "Hello {{Name}}, order total {{Total}} ({{Active}}) at {{At}}.",
            out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        values["Name"] = "Ada & <friends>";
        var service = new RenderSnapshotService(new CountingRenderer());

        RenderedContent snapshot = service.Render(template, schema, values);

        Assert.Equal(1, snapshot.Template.Version);
        Assert.Equal(template.Content, snapshot.Template.Content);
        Assert.Equal(template.ContentHash, snapshot.Template.ContentHash);
        Assert.Equal(
            "Hello Ada & <friends>, order total 12.50 (false) at 2026-12-21T03:15:00Z.",
            snapshot.PlainText);
        Assert.Equal(
            "Hello Ada &amp; &lt;friends&gt;, order total 12.50 (false) at 2026-12-21T03:15:00Z.",
            snapshot.HtmlText);
        Assert.Equal(Sha256Hex(snapshot.PlainText), snapshot.PlainSha256);
        Assert.Equal(Sha256Hex(snapshot.HtmlText), snapshot.HtmlSha256);
        Assert.Equal(Encoding.UTF8.GetByteCount(snapshot.PlainText), snapshot.PlainByteLength);
        Assert.Equal(Encoding.UTF8.GetByteCount(snapshot.HtmlText), snapshot.HtmlByteLength);
        Assert.Equal(Encoding.UTF8.GetBytes(snapshot.PlainText).Length, snapshot.PlainUtf8.Length);
        Assert.Equal(Encoding.UTF8.GetBytes(snapshot.HtmlText).Length, snapshot.HtmlUtf8.Length);
        Assert.NotEqual(snapshot.PlainSha256, snapshot.HtmlSha256);
        Assert.False(string.IsNullOrEmpty(snapshot.SchemaFingerprint));
        Assert.False(string.IsNullOrEmpty(snapshot.VariablesHash));
        Assert.True(snapshot.FrozenAt <= DateTimeOffset.UtcNow);

        // Recompute from the frozen spans: a snapshot that no longer matches its hashes is rejected.
        snapshot.Verify();

        Assert.Equal(1, service.PinnedSnapshotCount);
    }

    [Fact]
    public void Render_SameInputTwice_ReturnsSameFrozenInstanceAndRendersOnce()
    {
        TemplateVersion template = Published(1, "Hello {{Name}}", out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        var counting = new CountingRenderer();
        var service = new RenderSnapshotService(counting);

        RenderedContent first = service.Render(template, schema, values);
        RenderedContent second = service.Render(template, schema, values);

        Assert.Same(first, second);
        Assert.Equal(1, service.PinnedSnapshotCount);
        Assert.Equal(1, counting.PlainCalls);
        Assert.Equal(1, counting.HtmlCalls);
    }

    [Fact]
    public void RetryWithPinnedSnapshot_AfterNewVersion_ReturnsOriginalSnapshot()
    {
        TemplateVersion original = Published(
            1,
            "Hello {{Name}}, version one.",
            out _);
        TemplateVersion newer = Published(
            2,
            "Hello {{Name}}, version two.",
            out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        var service = new RenderSnapshotService(new CountingRenderer());

        RenderedContent first = service.Render(original, schema, values);
        RenderedContent replacement = service.Render(newer, schema, values);
        Assert.NotEqual(original.ContentHash, newer.ContentHash);
        Assert.Equal("Hello Ada, version two.", replacement.PlainText);

        // The retry pins the admission snapshot; the newer version must not replace it.
        RenderedContent retry = service.Render(original, schema, values, pinned: first);

        Assert.Same(first, retry);
        Assert.Equal(original.ContentHash, retry.Template.ContentHash);
        Assert.Equal("Hello Ada, version one.", retry.PlainText);
        Assert.NotEqual(replacement.PlainSha256, retry.PlainSha256);
        Assert.Equal(2, service.PinnedSnapshotCount);
    }

    [Fact]
    public void RenderNewVersion_ProducesANewSnapshotNotTheOldOne()
    {
        TemplateVersion original = Published(1, "Hello {{Name}}, version one.", out _);
        TemplateVersion newer = Published(2, "Hello {{Name}}, version two.", out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        var service = new RenderSnapshotService(new CountingRenderer());

        RenderedContent first = service.Render(original, schema, values);
        RenderedContent updated = service.Render(newer, schema, values);

        Assert.NotSame(first, updated);
        Assert.Equal(newer.ContentHash, updated.Template.ContentHash);
        Assert.Equal("Hello Ada, version two.", updated.PlainText);
        Assert.NotEqual(first.PlainSha256, updated.PlainSha256);
        Assert.NotEqual(first.HtmlSha256, updated.HtmlSha256);
    }

    [Fact]
    public void StalePinForOlderVersion_IsIgnored_AndTheRequestedVersionRenders()
    {
        TemplateVersion original = Published(1, "Hello {{Name}}, version one.", out _);
        TemplateVersion newer = Published(2, "Hello {{Name}}, version two.", out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        var service = new RenderSnapshotService(new CountingRenderer());

        RenderedContent first = service.Render(original, schema, values);
        RenderedContent requested = service.Render(newer, schema, values, pinned: first);

        Assert.NotSame(first, requested);
        Assert.Equal(newer.ContentHash, requested.Template.ContentHash);
        Assert.Equal("Hello Ada, version two.", requested.PlainText);
    }

    [Fact]
    public void DifferentVariables_RenderANewSnapshotAndDoNotReuseThePin()
    {
        TemplateVersion template = Published(1, "Hello {{Name}}, order total {{Total}}.", out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        var service = new RenderSnapshotService(new CountingRenderer());

        RenderedContent first = service.Render(template, schema, values);
        var changed = new Dictionary<string, string>(values, StringComparer.Ordinal)
        {
            ["Name"] = "Bob",
        };

        RenderedContent retry = service.Render(template, schema, changed, pinned: first);

        Assert.NotSame(first, retry);
        Assert.NotEqual(first.VariablesHash, retry.VariablesHash);
        Assert.Equal("Hello Bob, order total 12.50.", retry.PlainText);
        Assert.Equal("Hello Ada, order total 12.50.", first.PlainText);
        Assert.Equal(2, service.PinnedSnapshotCount);
    }

    [Fact]
    public void MissingRequiredVariable_ThrowsAndDoesNotPinAnySnapshot()
    {
        TemplateVersion template = Published(1, "Hello {{Name}}, order total {{Total}}.", out _);
        TemplateVariableSchema schema = Schema();
        var incomplete = Values();
        incomplete.Remove("Total");
        var service = new RenderSnapshotService(new CountingRenderer());

        Assert.Throws<TemplateRenderException>(() => service.Render(template, schema, incomplete));
        Assert.Throws<TemplateRenderException>(() => service.Render(template, schema, incomplete));
        Assert.Equal(0, service.PinnedSnapshotCount);

        RenderedContent valid = service.Render(template, schema, Values());
        Assert.Equal("Hello Ada, order total 12.50.", valid.PlainText);
        Assert.Equal(1, service.PinnedSnapshotCount);
        valid.Verify();
    }

    [Fact]
    public void UndeclaredSuppliedVariable_ThrowsAndDoesNotPin()
    {
        TemplateVersion template = Published(1, "Hello {{Name}}.", out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        values["Unexpected"] = "x";
        var service = new RenderSnapshotService(new CountingRenderer());

        Assert.Throws<TemplateRenderException>(() => service.Render(template, schema, values));
        Assert.Equal(0, service.PinnedSnapshotCount);

        var clean = Values();
        RenderedContent valid = service.Render(template, schema, clean);
        Assert.Equal("Hello Ada.", valid.PlainText);
        Assert.Equal(1, service.PinnedSnapshotCount);
    }

    [Fact]
    public void BlockedUriVariable_ThrowsAndDoesNotPin()
    {
        TemplateVersion template = Published(1, "Visit {{Url}}", out _);
        TemplateVariableSchema schema = TemplateVariableSchema.Create(new[]
        {
            TemplateVariableDefinition.Create("Url", TemplateVariableType.String, true, 2048),
        });
        var values = new Dictionary<string, string> { ["Url"] = "javascript:alert(1)" };
        var service = new RenderSnapshotService(new CountingRenderer());

        Assert.Throws<TemplateRenderException>(() => service.Render(template, schema, values));
        Assert.Equal(0, service.PinnedSnapshotCount);

        var safe = new Dictionary<string, string> { ["Url"] = "https://example.com/order/1" };
        RenderedContent valid = service.Render(template, schema, safe);
        Assert.Contains("https://example.com/order/1", valid.HtmlText);
        Assert.Equal(1, service.PinnedSnapshotCount);
    }

    [Fact]
    public void MalformedPlaceholder_ThrowsAndDoesNotPin()
    {
        TemplateVersion template = Published(1, "Hello {{Name", out _);
        TemplateVariableSchema schema = Schema();
        var service = new RenderSnapshotService(new CountingRenderer());

        Assert.Throws<TemplateRenderException>(() => service.Render(template, schema, Values()));
        Assert.Equal(0, service.PinnedSnapshotCount);
    }

    [Fact]
    public void NullArguments_ThrowArgumentNull()
    {
        TemplateVersion template = Published(1, "Hello {{Name}}.", out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        var service = new RenderSnapshotService(new CountingRenderer());

        Assert.Throws<ArgumentNullException>(() => service.Render(null!, schema, values));
        Assert.Throws<ArgumentNullException>(() => service.Render(template, null!, values));
        Assert.Throws<ArgumentNullException>(() => service.Render(template, schema, null!));
        Assert.Throws<ArgumentNullException>(() => new RenderSnapshotService(null!));
        Assert.Equal(0, service.PinnedSnapshotCount);
    }

    [Fact]
    public void SchemaFingerprint_DistinguishesEquivalentNamesWithDifferentBounds()
    {
        TemplateVersion template = Published(1, "Code: {{Code}}", out _);
        var loose = TemplateVariableSchema.Create(new[]
        {
            TemplateVariableDefinition.Create("Code", TemplateVariableType.String, true, 16),
        });
        var strict = TemplateVariableSchema.Create(new[]
        {
            TemplateVariableDefinition.Create("Code", TemplateVariableType.String, true, 8),
        });
        var values = new Dictionary<string, string> { ["Code"] = "123456789" }; // 9 chars
        var service = new RenderSnapshotService(new CountingRenderer());

        // The loose schema accepts the value; the strict schema rejects it, so the snapshots must
        // not collide even though the template and variables text are identical.
        RenderedContent looseSnapshot = service.Render(template, loose, values);
        Assert.Throws<TemplateRenderException>(() => service.Render(template, strict, values));

        RenderedContent strictRetry = service.Render(template, strict, new Dictionary<string, string> { ["Code"] = "12345678" },
            pinned: looseSnapshot);
        Assert.NotSame(looseSnapshot, strictRetry);
        Assert.Equal("Code: 12345678", strictRetry.PlainText);
    }

    [Fact]
    public void SameTemplateIdAcrossScopesAndApprovalStates_NeverReusesProvenance()
    {
        TemplateVersion original = Published(1, "Hello {{Name}}", out _);
        Scope other = Scope.Create(TenantId.Create("tenant_other_fixture"),
            AppId.Create("app_local_fixture"), StreamId.Create("stream_local_fixture"));
        TemplateDefinition definition = TemplateDefinition.Create(TemplateId, other, CreatedAt);
        TemplateVersion draft = TemplateVersion.CreateDraft(definition, 1, original.Content, CreatedAt);
        TemplateVersion published = TemplateVersion.Publish(draft, "other-approver", other, CreatedAt.AddMinutes(1));
        var service = new RenderSnapshotService(new CountingRenderer());
        RenderedContent first = service.Render(original, Schema(), Values());
        RenderedContent second = service.Render(published, Schema(), Values(), pinned: first);
        RenderedContent third = service.Render(draft, Schema(), Values(), pinned: second);
        Assert.NotSame(first, second);
        Assert.NotSame(second, third);
        Assert.Equal(other, second.Template.Template.Scope);
        Assert.Equal("other-approver", second.Template.ApprovedBy);
        Assert.True(third.Template.IsDraft);
        Assert.Equal(3, service.PinnedSnapshotCount);
    }

    [Fact]
    public void NullVariableDoesNotAliasAnExistingEmptyStringSnapshot()
    {
        TemplateVersion template = Published(1, "Code: {{Code}}", out _);
        var schema = TemplateVariableSchema.Create(new[]
        {
            TemplateVariableDefinition.Create("Code", TemplateVariableType.String, true, 8),
        });
        var service = new RenderSnapshotService(new CountingRenderer());
        var values = new Dictionary<string, string> { ["Code"] = string.Empty };
        RenderedContent first = service.Render(template, schema, values);
        values["Code"] = null!;
        Assert.Throws<TemplateRenderException>(() => service.Render(template, schema, values, pinned: first));
        Assert.Equal(1, service.PinnedSnapshotCount);
    }

    [Fact]
    public void InvalidUnicodeCannotAliasAValidReplacementCharacterSnapshot()
    {
        TemplateVersion template = Published(1, "Code: {{Code}}", out _);
        var schema = TemplateVariableSchema.Create(new[]
        {
            TemplateVariableDefinition.Create("Code", TemplateVariableType.String, true, 8),
        });
        var service = new RenderSnapshotService(new CountingRenderer());
        var values = new Dictionary<string, string> { ["Code"] = "\uFFFD" };
        RenderedContent first = service.Render(template, schema, values);
        Assert.Equal("Code: \uFFFD", first.PlainText);
        values["Code"] = "\uD800";
        Assert.Throws<TemplateRenderException>(() => service.Render(template, schema, values, pinned: first));
        Assert.Throws<TemplateRenderException>(() => service.Render(template, schema, values));
        values["Code"] = "\uFFFD";
        values["\uD800"] = "invalid";
        Assert.Throws<TemplateRenderException>(() => service.Render(template, schema, values));
        Assert.Equal(1, service.PinnedSnapshotCount);
    }

    [Fact]
    public void SnapshotVerify_AcceptsAFreshSnapshot()
    {
        TemplateVersion template = Published(1, "Hello {{Name}}", out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        var service = new RenderSnapshotService(new CountingRenderer());

        RenderedContent snapshot = service.Render(template, schema, values);
        snapshot.Verify(); // must not throw
        Assert.Equal("Hello Ada", snapshot.PlainText);
    }
}