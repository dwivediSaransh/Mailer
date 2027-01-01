using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailer.Application.Intake;
using Mailer.Application.Templates;
using Mailer.Domain.Templates;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

public sealed class RenderSnapshotEnvelopeTests
{
    private const string TemplateId = "welcome_email";

    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 21, 3, 15, 0, TimeSpan.Zero);

    private static Scope TenantScope() => Scope.Create(
        TenantId.Create("tenant_local_fixture"),
        AppId.Create("app_local_fixture"),
        StreamId.Create("stream_local_fixture"));

    private static RenderedContent CreateSnapshot(
        string plainContent = "Hello {{Name}}, order total {{Total}}.",
        string? htmlOverride = null)
    {
        var definition = TemplateDefinition.Create(TemplateId, TenantScope(), CreatedAt);
        var draft = TemplateVersion.CreateDraft(definition, 1, plainContent, CreatedAt);
        var published = TemplateVersion.Publish(draft, "fixture-approver", TenantScope(), CreatedAt.AddMinutes(1));
        var schema = TemplateVariableSchema.Create(new[]
        {
            TemplateVariableDefinition.Create("Name", TemplateVariableType.String, true, 64),
            TemplateVariableDefinition.Create("Total", TemplateVariableType.Number, true, 32),
        });
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Name"] = "Ada",
            ["Total"] = "12.50",
        };

        if (htmlOverride is not null)
        {
            var customService = new RenderSnapshotService(new FixedRenderer(plainContent, htmlOverride));
            return customService.Render(published, schema, variables);
        }

        var service = new RenderSnapshotService();
        return service.Render(published, schema, variables);
    }

    private static byte[] SerializeLegacyV1(RenderedContent rendered) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            templateId = rendered.Template.Template.TemplateId,
            templateVersion = rendered.Template.Version,
            templateContentHash = rendered.Template.ContentHash,
            schemaFingerprint = rendered.SchemaFingerprint,
            variablesHash = rendered.VariablesHash,
            plainText = rendered.PlainText,
            html = rendered.HtmlText,
            plainSha256 = rendered.PlainSha256,
            htmlSha256 = rendered.HtmlSha256,
            frozenAt = rendered.FrozenAt
        });

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    [Fact]
    public void Serialize_RetainsExactV1WireContract()
    {
        RenderedContent rendered = CreateSnapshot();

        byte[] legacyBytes = SerializeLegacyV1(rendered);
        byte[] codecBytes = RenderSnapshotEnvelope.Serialize(rendered);

        Assert.Equal(legacyBytes, codecBytes);

        using var json = JsonDocument.Parse(codecBytes);
        JsonElement root = json.RootElement;
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal(rendered.Template.Template.TemplateId, root.GetProperty("templateId").GetString());
        Assert.Equal(rendered.Template.Version, root.GetProperty("templateVersion").GetInt32());
        Assert.Equal(rendered.Template.ContentHash, root.GetProperty("templateContentHash").GetString());
        Assert.Equal(rendered.SchemaFingerprint, root.GetProperty("schemaFingerprint").GetString());
        Assert.Equal(rendered.VariablesHash, root.GetProperty("variablesHash").GetString());
        Assert.Equal(rendered.PlainText, root.GetProperty("plainText").GetString());
        Assert.Equal(rendered.HtmlText, root.GetProperty("html").GetString());
        Assert.Equal(rendered.PlainSha256, root.GetProperty("plainSha256").GetString());
        Assert.Equal(rendered.HtmlSha256, root.GetProperty("htmlSha256").GetString());
        Assert.Equal(rendered.FrozenAt, root.GetProperty("frozenAt").GetDateTimeOffset());
    }

    [Fact]
    public void Deserialize_ReadsKnownLegacyV1EnvelopeAndRoundTrips()
    {
        RenderedContent rendered = CreateSnapshot();
        byte[] legacyBytes = SerializeLegacyV1(rendered);

        RenderSnapshotEnvelope envelope = RenderSnapshotEnvelope.Deserialize(legacyBytes);

        Assert.Equal(1, envelope.Version);
        Assert.Equal(rendered.Template.Template.TemplateId, envelope.TemplateId);
        Assert.Equal(rendered.Template.Version, envelope.TemplateVersion);
        Assert.Equal(rendered.Template.ContentHash, envelope.TemplateContentHash);
        Assert.Equal(rendered.SchemaFingerprint, envelope.SchemaFingerprint);
        Assert.Equal(rendered.VariablesHash, envelope.VariablesHash);
        Assert.Equal(rendered.PlainText, envelope.PlainText);
        Assert.Equal(rendered.HtmlText, envelope.Html);
        Assert.Equal(rendered.PlainSha256, envelope.PlainSha256);
        Assert.Equal(rendered.HtmlSha256, envelope.HtmlSha256);
        Assert.Equal(rendered.FrozenAt, envelope.FrozenAt);
        Assert.Equal(rendered.PlainByteLength, envelope.PlainByteLength);
        Assert.Equal(rendered.HtmlByteLength, envelope.HtmlByteLength);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Deserialize_RejectsDuplicateVersion(int duplicateVersion)
    {
        string legacyJson = Encoding.UTF8.GetString(SerializeLegacyV1(CreateSnapshot()));
        string duplicateVersionJson = legacyJson.Insert(1, $"\"version\":{duplicateVersion},");

        Assert.Throws<InvalidDataException>(() =>
            RenderSnapshotEnvelope.Deserialize(Encoding.UTF8.GetBytes(duplicateVersionJson)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(-1)]
    public void Deserialize_RejectsUnknownVersion(int version)
    {
        RenderedContent rendered = CreateSnapshot();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version,
            templateId = rendered.Template.Template.TemplateId,
            templateVersion = rendered.Template.Version,
            templateContentHash = rendered.Template.ContentHash,
            schemaFingerprint = rendered.SchemaFingerprint,
            variablesHash = rendered.VariablesHash,
            plainText = rendered.PlainText,
            html = rendered.HtmlText,
            plainSha256 = rendered.PlainSha256,
            htmlSha256 = rendered.HtmlSha256,
            frozenAt = rendered.FrozenAt
        });

        var ex = Assert.Throws<InvalidDataException>(() => RenderSnapshotEnvelope.Deserialize(bytes));
        Assert.DoesNotContain(rendered.PlainText, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Deserialize_RejectsTamperedPlainOrHtmlHashesWithoutLeakingPayload()
    {
        RenderedContent rendered = CreateSnapshot();
        string wrongHash = new string('0', 64);

        byte[] tamperedPlainHash = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            templateId = rendered.Template.Template.TemplateId,
            templateVersion = rendered.Template.Version,
            templateContentHash = rendered.Template.ContentHash,
            schemaFingerprint = rendered.SchemaFingerprint,
            variablesHash = rendered.VariablesHash,
            plainText = rendered.PlainText,
            html = rendered.HtmlText,
            plainSha256 = wrongHash,
            htmlSha256 = rendered.HtmlSha256,
            frozenAt = rendered.FrozenAt
        });

        var plainEx = Assert.Throws<InvalidDataException>(() => RenderSnapshotEnvelope.Deserialize(tamperedPlainHash));
        Assert.DoesNotContain(rendered.PlainText, plainEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(rendered.HtmlText, plainEx.Message, StringComparison.Ordinal);

        byte[] tamperedHtmlBody = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            templateId = rendered.Template.Template.TemplateId,
            templateVersion = rendered.Template.Version,
            templateContentHash = rendered.Template.ContentHash,
            schemaFingerprint = rendered.SchemaFingerprint,
            variablesHash = rendered.VariablesHash,
            plainText = rendered.PlainText,
            html = rendered.HtmlText + "<!-- tampered -->",
            plainSha256 = rendered.PlainSha256,
            htmlSha256 = rendered.HtmlSha256,
            frozenAt = rendered.FrozenAt
        });

        var htmlEx = Assert.Throws<InvalidDataException>(() => RenderSnapshotEnvelope.Deserialize(tamperedHtmlBody));
        Assert.DoesNotContain("tampered", htmlEx.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"version\":1}")]
    [InlineData("{\"version\":\"1\",\"templateId\":\"t\",\"templateVersion\":1}")]
    public void Deserialize_RejectsMalformedOrIncompleteJson(string rawJson)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(rawJson);
        Assert.Throws<InvalidDataException>(() => RenderSnapshotEnvelope.Deserialize(bytes));
    }

    [Fact]
    public void Deserialize_RejectsExtraUnmappedFieldsAndInvalidMetadata()
    {
        RenderedContent rendered = CreateSnapshot();

        byte[] extraField = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            templateId = rendered.Template.Template.TemplateId,
            templateVersion = rendered.Template.Version,
            templateContentHash = rendered.Template.ContentHash,
            schemaFingerprint = rendered.SchemaFingerprint,
            variablesHash = rendered.VariablesHash,
            plainText = rendered.PlainText,
            html = rendered.HtmlText,
            plainSha256 = rendered.PlainSha256,
            htmlSha256 = rendered.HtmlSha256,
            frozenAt = rendered.FrozenAt,
            unexpected = "extra"
        });
        Assert.Throws<InvalidDataException>(() => RenderSnapshotEnvelope.Deserialize(extraField));

        byte[] badTemplateContentHash = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            templateId = rendered.Template.Template.TemplateId,
            templateVersion = rendered.Template.Version,
            templateContentHash = rendered.Template.ContentHash.ToUpperInvariant(),
            schemaFingerprint = rendered.SchemaFingerprint,
            variablesHash = rendered.VariablesHash,
            plainText = rendered.PlainText,
            html = rendered.HtmlText,
            plainSha256 = rendered.PlainSha256,
            htmlSha256 = rendered.HtmlSha256,
            frozenAt = rendered.FrozenAt
        });
        Assert.Throws<InvalidDataException>(() => RenderSnapshotEnvelope.Deserialize(badTemplateContentHash));

        byte[] defaultFrozenAt = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            templateId = rendered.Template.Template.TemplateId,
            templateVersion = rendered.Template.Version,
            templateContentHash = rendered.Template.ContentHash,
            schemaFingerprint = rendered.SchemaFingerprint,
            variablesHash = rendered.VariablesHash,
            plainText = rendered.PlainText,
            html = rendered.HtmlText,
            plainSha256 = rendered.PlainSha256,
            htmlSha256 = rendered.HtmlSha256,
            frozenAt = default(DateTimeOffset)
        });
        Assert.Throws<InvalidDataException>(() => RenderSnapshotEnvelope.Deserialize(defaultFrozenAt));
    }

    [Fact]
    public void Deserialize_RejectsOversizedEnvelopeAndOversizedComposedContent()
    {
        byte[] oversizedEnvelope = new byte[RenderSnapshotEnvelope.MaxEnvelopeBytes + 1];
        Array.Fill(oversizedEnvelope, (byte)' ');
        Assert.Throws<InvalidDataException>(() => RenderSnapshotEnvelope.Deserialize(oversizedEnvelope));

        RenderedContent baseline = CreateSnapshot();
        string hugePlain = new string('a', IntakeLimits.DefaultMaxComposedMessageBytes + 1);
        byte[] oversizedContentEnvelope = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            templateId = baseline.Template.Template.TemplateId,
            templateVersion = baseline.Template.Version,
            templateContentHash = baseline.Template.ContentHash,
            schemaFingerprint = baseline.SchemaFingerprint,
            variablesHash = baseline.VariablesHash,
            plainText = hugePlain,
            html = "<p>ok</p>",
            plainSha256 = Sha256Hex(hugePlain),
            htmlSha256 = Sha256Hex("<p>ok</p>"),
            frozenAt = baseline.FrozenAt
        });

        Assert.True(oversizedContentEnvelope.Length < RenderSnapshotEnvelope.MaxEnvelopeBytes);
        Assert.Throws<InvalidDataException>(() => RenderSnapshotEnvelope.Deserialize(oversizedContentEnvelope));
    }

    [Fact]
    public void Serialize_RejectsOversizedComposedContent()
    {
        string oversized = new string('x', IntakeLimits.DefaultMaxComposedMessageBytes + 1);
        RenderedContent rendered = CreateSnapshot(plainContent: "ok", htmlOverride: oversized);

        Assert.Throws<InvalidOperationException>(() => RenderSnapshotEnvelope.Serialize(rendered));
    }

    private sealed class FixedRenderer(string plain, string html) : ITemplateRenderer
    {
        public string RenderPlain(
            TemplateVersion version,
            TemplateVariableSchema schema,
            IReadOnlyDictionary<string, string> variables) => plain;

        public string RenderHtml(
            TemplateVersion version,
            TemplateVariableSchema schema,
            IReadOnlyDictionary<string, string> variables) => html;
    }
}
