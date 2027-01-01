using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Intake;
using Mailer.Application.Templates;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Mailer.Worker.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using TemplateDomain = Mailer.Domain.Templates;

namespace Mailer.Tests;

/// <summary>
/// Focused integration and failure-mode tests for <see cref="ProtectedRenderSnapshotReader"/>
/// using <see cref="IntakeMigrationFixture"/> and <see cref="EphemeralDataProtectionProvider"/>.
/// </summary>
public sealed class ProtectedRenderSnapshotReaderTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan ExplicitTtl = TimeSpan.FromDays(7);

    private static readonly Scope AcmeBillingTransactional = Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    private static readonly Scope ForeignTenantScope = Scope.Create(
        TenantId.Create("globex"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    private static readonly Scope ForeignAppScope = Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("marketing"),
        StreamId.Create("transactional"));

    private static readonly Scope ForeignStreamScope = Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("billing"),
        StreamId.Create("bulk"));

    private readonly IntakeMigrationFixture _fixture;

    public ProtectedRenderSnapshotReaderTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();

        if (!await ColumnExistsAsync("mailer_outbox", "lease_id"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("007_outbox_claim_fence.sql"));
        }

        if (!await TableExistsAsync("mailer_delivery_events"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("007_events.sql"));
        }

        if (!await TableExistsAsync("mailer_suppressions"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("008_suppression.sql"));
        }

        if (!await TableExistsAsync("mailer_rendered_payloads"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("010_retention_audit.sql"));
        }

        await _fixture.ExecuteAsync(
            "TRUNCATE TABLE mailer_retention_audit, mailer_rendered_payloads, mailer_suppressions, mailer_delivery_events CASCADE;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ReadAsync_ReadsMatchingWriterFormatBytesFromScopedStore()
    {
        var provider = new EphemeralDataProtectionProvider();
        RenderedContent rendered = CreateRenderedSnapshot(AcmeBillingTransactional);
        Guid messageId = await SeedMessageWithProtectedPayloadAsync(
            AcmeBillingTransactional,
            rendered,
            provider,
            AcmeBillingTransactional,
            Now.AddMinutes(-5));

        var reader = new ProtectedRenderSnapshotReader(new ContextFactory(_fixture), provider);
        RenderSnapshotEnvelope? envelope = await reader.ReadAsync(messageId, AcmeBillingTransactional);

        Assert.NotNull(envelope);
        Assert.Equal(RenderSnapshotEnvelope.CurrentVersion, envelope.Version);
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
    }

    [Fact]
    public async Task ReadAsync_ReturnsNullForForeignTenantAppStreamAndMissingMessage()
    {
        var provider = new EphemeralDataProtectionProvider();
        RenderedContent rendered = CreateRenderedSnapshot(AcmeBillingTransactional);
        Guid messageId = await SeedMessageWithProtectedPayloadAsync(
            AcmeBillingTransactional,
            rendered,
            provider,
            AcmeBillingTransactional,
            Now.AddMinutes(-5));

        var reader = new ProtectedRenderSnapshotReader(new ContextFactory(_fixture), provider);

        Assert.Null(await reader.ReadAsync(messageId, ForeignTenantScope));
        Assert.Null(await reader.ReadAsync(messageId, ForeignAppScope));
        Assert.Null(await reader.ReadAsync(messageId, ForeignStreamScope));
        Assert.Null(await reader.ReadAsync(Guid.NewGuid(), AcmeBillingTransactional));
    }

    [Fact]
    public async Task ReadAsync_ReturnsNullAfterRetentionExpiresPayload()
    {
        var provider = new EphemeralDataProtectionProvider();
        RenderedContent rendered = CreateRenderedSnapshot(AcmeBillingTransactional);
        DateTimeOffset renderedAt = Now.AddDays(-8);
        DateTimeOffset terminalAt = Now.AddDays(-7).AddMinutes(-5);
        Guid messageId = await SeedMessageWithProtectedPayloadAsync(
            AcmeBillingTransactional,
            rendered,
            provider,
            AcmeBillingTransactional,
            renderedAt,
            OutboxState.Sent,
            terminalAt);

        await using (var context = _fixture.CreateContext())
        {
            var store = new RetentionStore(context);
            var expired = await store.ExpireEligiblePayloadAsync(
                messageId,
                AcmeBillingTransactional,
                ExplicitTtl,
                new FixedTimeProvider(Now));
            Assert.Equal(RetentionExpiryStatus.Expired, expired.Status);
        }

        var reader = new ProtectedRenderSnapshotReader(new ContextFactory(_fixture), provider);
        Assert.Null(await reader.ReadAsync(messageId, AcmeBillingTransactional));
    }

    [Fact]
    public void Constructor_RefusesNullDependencies()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new ProtectedRenderSnapshotReader(null!, new EphemeralDataProtectionProvider()));
        Assert.Throws<ArgumentNullException>(() =>
            new ProtectedRenderSnapshotReader(new ContextFactory(_fixture), null!));
    }

    [Fact]
    public async Task ReadAsync_RefusesEmptyMessageIdAndDefaultScope()
    {
        var reader = new ProtectedRenderSnapshotReader(
            new ContextFactory(_fixture),
            new EphemeralDataProtectionProvider());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.ReadAsync(Guid.Empty, AcmeBillingTransactional));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.ReadAsync(Guid.NewGuid(), default));
    }

    [Fact]
    public async Task ReadAsync_RefusesWrongProviderAndMismatchedPurposes()
    {
        var writerProvider = new EphemeralDataProtectionProvider();
        var wrongProvider = new EphemeralDataProtectionProvider();
        RenderedContent rendered = CreateRenderedSnapshot(AcmeBillingTransactional);

        Guid messageId = await SeedMessageWithProtectedPayloadAsync(
            AcmeBillingTransactional,
            rendered,
            writerProvider,
            AcmeBillingTransactional,
            Now.AddMinutes(-5));

        var wrongProviderReader = new ProtectedRenderSnapshotReader(new ContextFactory(_fixture), wrongProvider);
        await Assert.ThrowsAsync<CryptographicException>(() =>
            wrongProviderReader.ReadAsync(messageId, AcmeBillingTransactional));

        // Payload encrypted with a different scope purpose (foreign tenant)
        Guid wrongScopePurposeId = await SeedMessageWithProtectedPayloadAsync(
            AcmeBillingTransactional,
            rendered,
            writerProvider,
            ForeignTenantScope,
            Now.AddMinutes(-5));
        var validReader = new ProtectedRenderSnapshotReader(new ContextFactory(_fixture), writerProvider);
        await Assert.ThrowsAsync<CryptographicException>(() =>
            validReader.ReadAsync(wrongScopePurposeId, AcmeBillingTransactional));

        // Payload encrypted with a different message UUID
        Guid wrongMessagePurposeId = await SeedMessageAsync(AcmeBillingTransactional, Now.AddMinutes(-5));
        byte[] plaintext = RenderSnapshotEnvelope.Serialize(rendered);
        byte[] wrongUuidCiphertext = CreateIntakeProtector(writerProvider, AcmeBillingTransactional, Guid.NewGuid())
            .Protect(plaintext);
        await StoreRawPayloadAsync(wrongMessagePurposeId, AcmeBillingTransactional, wrongUuidCiphertext,
            ProtectedRenderSnapshotReader.ProtectionVersion, Now.AddMinutes(-5));
        await Assert.ThrowsAsync<CryptographicException>(() =>
            validReader.ReadAsync(wrongMessagePurposeId, AcmeBillingTransactional));

        // Payload encrypted with UUID in "D" format instead of "N" format
        Guid dashedFormatId = await SeedMessageAsync(AcmeBillingTransactional, Now.AddMinutes(-5));
        byte[] dashedCiphertext = writerProvider
            .CreateProtector(
                ProtectedRenderSnapshotReader.ProtectionVersion,
                AcmeBillingTransactional.Tenant.Value,
                AcmeBillingTransactional.App.Value,
                AcmeBillingTransactional.Stream.Value,
                dashedFormatId.ToString("D"))
            .Protect(plaintext);
        await StoreRawPayloadAsync(dashedFormatId, AcmeBillingTransactional, dashedCiphertext,
            ProtectedRenderSnapshotReader.ProtectionVersion, Now.AddMinutes(-5));
        await Assert.ThrowsAsync<CryptographicException>(() =>
            validReader.ReadAsync(dashedFormatId, AcmeBillingTransactional));
    }

    [Theory]
    [InlineData("fixture:v1")]
    [InlineData("mailer/render-snapshot/v2")]
    public async Task ReadAsync_RefusesUnknownProtectionReference(string keyId)
    {
        var provider = new EphemeralDataProtectionProvider();
        RenderedContent rendered = CreateRenderedSnapshot(AcmeBillingTransactional);
        Guid messageId = await SeedMessageWithProtectedPayloadAsync(
            AcmeBillingTransactional,
            rendered,
            provider,
            AcmeBillingTransactional,
            Now.AddMinutes(-5),
            keyIdOverride: keyId);

        var reader = new ProtectedRenderSnapshotReader(new ContextFactory(_fixture), provider);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.ReadAsync(messageId, AcmeBillingTransactional));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ReadAsync_RefusesMissingProtectionReference(string keyId)
    {
        var provider = new EphemeralDataProtectionProvider();
        RenderedContent rendered = CreateRenderedSnapshot(AcmeBillingTransactional);
        Guid messageId = await SeedMessageAsync(AcmeBillingTransactional, Now.AddMinutes(-5));
        byte[] plaintext = RenderSnapshotEnvelope.Serialize(rendered);
        byte[] ciphertext = CreateIntakeProtector(provider, AcmeBillingTransactional, messageId).Protect(plaintext);

        await _fixture.ExecuteAsync("ALTER TABLE mailer_rendered_payloads DROP CONSTRAINT ck_mailer_rendered_payloads_key_id;");
        try
        {
            await StoreRawPayloadAsync(messageId, AcmeBillingTransactional, ciphertext, keyId, Now.AddMinutes(-5));
            var reader = new ProtectedRenderSnapshotReader(new ContextFactory(_fixture), provider);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                reader.ReadAsync(messageId, AcmeBillingTransactional));
        }
        finally
        {
            await _fixture.ExecuteAsync($"""
                DELETE FROM mailer_rendered_payloads WHERE message_id = '{messageId}';
                ALTER TABLE mailer_rendered_payloads
                    ADD CONSTRAINT ck_mailer_rendered_payloads_key_id CHECK (length(btrim(key_id)) > 0);
                """);
        }
    }

    [Fact]
    public async Task ReadAsync_RefusesTamperedEmptyAndOversizedCiphertext()
    {
        var provider = new EphemeralDataProtectionProvider();
        RenderedContent rendered = CreateRenderedSnapshot(AcmeBillingTransactional);

        // Tampered ciphertext
        Guid tamperedId = await SeedMessageWithProtectedPayloadAsync(
            AcmeBillingTransactional,
            rendered,
            provider,
            AcmeBillingTransactional,
            Now.AddMinutes(-5));
        await _fixture.ExecuteAsync($"""
            UPDATE mailer_rendered_payloads
            SET encrypted_payload = set_byte(
                encrypted_payload,
                octet_length(encrypted_payload) - 1,
                get_byte(encrypted_payload, octet_length(encrypted_payload) - 1) # 255)
            WHERE message_id = '{tamperedId}';
            """);

        var reader = new ProtectedRenderSnapshotReader(new ContextFactory(_fixture), provider);
        await Assert.ThrowsAsync<CryptographicException>(() =>
            reader.ReadAsync(tamperedId, AcmeBillingTransactional));

        // Empty ciphertext
        Guid emptyId = await SeedMessageAsync(AcmeBillingTransactional, Now.AddMinutes(-5));
        await _fixture.ExecuteAsync("ALTER TABLE mailer_rendered_payloads DROP CONSTRAINT ck_mailer_rendered_payloads_payload_nonempty;");
        try
        {
            await StoreRawPayloadAsync(emptyId, AcmeBillingTransactional, Array.Empty<byte>(),
                ProtectedRenderSnapshotReader.ProtectionVersion, Now.AddMinutes(-5));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                reader.ReadAsync(emptyId, AcmeBillingTransactional));
        }
        finally
        {
            await _fixture.ExecuteAsync($"""
                DELETE FROM mailer_rendered_payloads WHERE message_id = '{emptyId}';
                ALTER TABLE mailer_rendered_payloads
                    ADD CONSTRAINT ck_mailer_rendered_payloads_payload_nonempty CHECK (octet_length(encrypted_payload) > 0);
                """);
        }

        // Oversized ciphertext must be rejected before calling Unprotect
        Guid oversizedId = await SeedMessageAsync(AcmeBillingTransactional, Now.AddMinutes(-5));
        byte[] oversized = new byte[ProtectedRenderSnapshotReader.MaxCiphertextBytes + 1];
        oversized[0] = 0x09;
        await StoreRawPayloadAsync(oversizedId, AcmeBillingTransactional, oversized,
            ProtectedRenderSnapshotReader.ProtectionVersion, Now.AddMinutes(-5));

        var spyProvider = new SpyDataProtectionProvider(Array.Empty<byte>());
        var spyReader = new ProtectedRenderSnapshotReader(new ContextFactory(_fixture), spyProvider);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            spyReader.ReadAsync(oversizedId, AcmeBillingTransactional));
        Assert.Equal(0, spyProvider.UnprotectCalls);
    }

    [Fact]
    public async Task ReadAsync_RefusesMalformedProtectedJsonAndClearsTemporaryPlaintextBuffer()
    {
        var provider = new EphemeralDataProtectionProvider();
        Guid messageId = await SeedMessageAsync(AcmeBillingTransactional, Now.AddMinutes(-5));
        byte[] malformedJson = Encoding.UTF8.GetBytes("{\"version\":1,\"plainText\":\"corrupt\"}");
        byte[] ciphertext = CreateIntakeProtector(provider, AcmeBillingTransactional, messageId).Protect(malformedJson);
        await StoreRawPayloadAsync(messageId, AcmeBillingTransactional, ciphertext,
            ProtectedRenderSnapshotReader.ProtectionVersion, Now.AddMinutes(-5));

        var realReader = new ProtectedRenderSnapshotReader(new ContextFactory(_fixture), provider);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            realReader.ReadAsync(messageId, AcmeBillingTransactional));

        // Verify the temporary plaintext buffer returned by Unprotect is zeroed even when deserialization fails.
        byte[] trackedBuffer = Encoding.UTF8.GetBytes("{\"version\":1,\"plainText\":\"secret-body\"}");
        var spyProvider = new SpyDataProtectionProvider(trackedBuffer);
        var spyReader = new ProtectedRenderSnapshotReader(new ContextFactory(_fixture), spyProvider);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            spyReader.ReadAsync(messageId, AcmeBillingTransactional));
        Assert.Equal(1, spyProvider.UnprotectCalls);
        Assert.All(trackedBuffer, b => Assert.Equal((byte)0, b));
    }

    [Fact]
    public async Task ReadAsync_PreservesCancellationAndStoreFailures()
    {
        var provider = new EphemeralDataProtectionProvider();
        var reader = new ProtectedRenderSnapshotReader(new ContextFactory(_fixture), provider);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.ReadAsync(Guid.NewGuid(), AcmeBillingTransactional, cts.Token));

        var failingReader = new ProtectedRenderSnapshotReader(new FailingContextFactory(), provider);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            failingReader.ReadAsync(Guid.NewGuid(), AcmeBillingTransactional));
        Assert.Equal("Simulated store connection failure.", ex.Message);
    }

    private static IDataProtector CreateIntakeProtector(
        IDataProtectionProvider provider,
        Scope scope,
        Guid messageId) =>
        provider.CreateProtector(
            ProtectedRenderSnapshotReader.ProtectionVersion,
            scope.Tenant.Value,
            scope.App.Value,
            scope.Stream.Value,
            messageId.ToString("N"));

    private static RenderedContent CreateRenderedSnapshot(Scope scope)
    {
        var definition = TemplateDomain.TemplateDefinition.Create("welcome", scope, Now.AddDays(-10));
        var draft = TemplateDomain.TemplateVersion.CreateDraft(definition, 1, "Hello {{Name}}", Now.AddDays(-10));
        var published = TemplateDomain.TemplateVersion.Publish(draft, "fixture-approver", scope, Now.AddDays(-9));
        var schema = TemplateVariableSchema.Create(new[]
        {
            TemplateVariableDefinition.Create("Name", TemplateVariableType.String, true, 64)
        });
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Name"] = "Ada"
        };
        return new RenderSnapshotService().Render(published, schema, variables);
    }

    private async Task<Guid> SeedMessageAsync(
        Scope scope,
        DateTimeOffset createdAt,
        OutboxState state = OutboxState.Pending,
        DateTimeOffset? terminalAt = null)
    {
        var sender = SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim");
        var recipient = Recipient.Create("ada@fixture.invalid", 0, createdAt);
        var message = Message.Create(
            scope,
            sender,
            "welcome",
            1,
            new Dictionary<string, string> { ["Name"] = "Ada" },
            [recipient],
            Now.AddHours(1),
            createdAt);

        await using var context = _fixture.CreateContext();
        var intake = new IntakeStore(context);
        var submit = await intake.SubmitAsync(message, $"key-{message.Id:N}", Now.AddDays(1), createdAt);
        Assert.True(submit.IsNew);

        if (state != OutboxState.Pending)
        {
            await _fixture.ExecuteAsync($"""
                UPDATE mailer_outbox
                SET state = {(int)state}
                WHERE message_id = '{message.Id}';
                """);
        }

        if (terminalAt is DateTimeOffset occurredAt)
        {
            await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
            await conn.OpenAsync();
            await using var evtCmd = new NpgsqlCommand(
                """
                INSERT INTO mailer_delivery_events (
                    id, event_id, schema_version, tenant_id, message_id, recipient_id,
                    attempt_id, route_version_id, event_type, occurred_at, observed_at,
                    provenance_class, source_namespace, source_event_id, quarantined,
                    quarantine_reason, raw_event_ref, created_at)
                VALUES (
                    @id, @event_id, 'v1', @tenant_id, @message_id, @recipient_id,
                    @attempt_id, 'route-v1', @event_type, @occurred_at, @observed_at,
                    @provenance_class, 'fixture.dispatch', @source_event_id, false,
                    NULL, NULL, @created_at);
                """,
                conn);
            evtCmd.Parameters.AddWithValue("@id", Guid.NewGuid());
            evtCmd.Parameters.AddWithValue("@event_id", $"evt-{Guid.NewGuid():N}");
            evtCmd.Parameters.AddWithValue("@tenant_id", scope.Tenant.Value);
            evtCmd.Parameters.AddWithValue("@message_id", message.Id);
            evtCmd.Parameters.AddWithValue("@recipient_id", recipient.Id);
            evtCmd.Parameters.AddWithValue("@attempt_id", Guid.NewGuid());
            evtCmd.Parameters.AddWithValue("@event_type", (int)DeliveryEventType.AcceptedByTransport);
            evtCmd.Parameters.AddWithValue("@occurred_at", occurredAt.ToUniversalTime());
            evtCmd.Parameters.AddWithValue("@observed_at", occurredAt.ToUniversalTime());
            evtCmd.Parameters.AddWithValue("@provenance_class", (int)DeliveryProvenanceClass.ServerObserved);
            evtCmd.Parameters.AddWithValue("@source_event_id", $"src-{Guid.NewGuid():N}");
            evtCmd.Parameters.AddWithValue("@created_at", occurredAt.ToUniversalTime());
            await evtCmd.ExecuteNonQueryAsync();
        }

        return message.Id;
    }

    private async Task<Guid> SeedMessageWithProtectedPayloadAsync(
        Scope messageScope,
        RenderedContent rendered,
        IDataProtectionProvider provider,
        Scope protectorScope,
        DateTimeOffset renderedAt,
        OutboxState state = OutboxState.Pending,
        DateTimeOffset? terminalAt = null,
        string? keyIdOverride = null)
    {
        Guid messageId = await SeedMessageAsync(messageScope, renderedAt, state, terminalAt);
        byte[] plaintext = RenderSnapshotEnvelope.Serialize(rendered);
        byte[] ciphertext;
        try
        {
            ciphertext = CreateIntakeProtector(provider, protectorScope, messageId).Protect(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        await StoreRawPayloadAsync(
            messageId,
            messageScope,
            ciphertext,
            keyIdOverride ?? ProtectedRenderSnapshotReader.ProtectionVersion,
            renderedAt);

        return messageId;
    }

    private async Task StoreRawPayloadAsync(
        Guid messageId,
        Scope scope,
        byte[] ciphertext,
        string keyId,
        DateTimeOffset renderedAt)
    {
        if (ciphertext.Length > 0 && !string.IsNullOrWhiteSpace(keyId))
        {
            await using var context = _fixture.CreateContext();
            var store = new RetentionStore(context);
            await store.StoreEncryptedPayloadAsync(messageId, scope, ciphertext, keyId, renderedAt.ToUniversalTime());
            return;
        }

        // Seed malformed/empty rows directly to verify reader defense-in-depth beyond store-time validation.
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO mailer_rendered_payloads (
                message_id, tenant_id, app_id, stream_id, encrypted_payload, key_id, rendered_at, created_at)
            VALUES (
                @message_id, @tenant_id, @app_id, @stream_id, @encrypted_payload, @key_id, @rendered_at, @created_at);
            """,
            conn);
        cmd.Parameters.AddWithValue("@message_id", messageId);
        cmd.Parameters.AddWithValue("@tenant_id", scope.Tenant.Value);
        cmd.Parameters.AddWithValue("@app_id", scope.App.Value);
        cmd.Parameters.AddWithValue("@stream_id", scope.Stream.Value);
        cmd.Parameters.AddWithValue("@encrypted_payload", ciphertext);
        cmd.Parameters.AddWithValue("@key_id", keyId);
        cmd.Parameters.AddWithValue("@rendered_at", renderedAt.ToUniversalTime());
        cmd.Parameters.AddWithValue("@created_at", renderedAt.ToUniversalTime());
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<bool> TableExistsAsync(string tableName) =>
        await _fixture.ScalarAsync<bool>(
            $"SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{tableName}');");

    private async Task<bool> ColumnExistsAsync(string tableName, string columnName) =>
        await _fixture.ScalarAsync<bool>(
            $"SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = '{tableName}' AND column_name = '{columnName}');");

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class ContextFactory(IntakeMigrationFixture fixture) : IDbContextFactory<MailerDbContext>
    {
        public MailerDbContext CreateDbContext() => fixture.CreateContext();
    }

    private sealed class FailingContextFactory : IDbContextFactory<MailerDbContext>
    {
        public MailerDbContext CreateDbContext() =>
            throw new InvalidOperationException("Simulated store connection failure.");
    }

    private sealed class SpyDataProtectionProvider(byte[] unprotectBuffer) : IDataProtectionProvider, IDataProtector
    {
        public int UnprotectCalls { get; private set; }

        public IDataProtector CreateProtector(string purpose) => this;

        public byte[] Protect(byte[] plaintext) => throw new NotSupportedException();

        public byte[] Unprotect(byte[] protectedData)
        {
            UnprotectCalls++;
            return unprotectBuffer;
        }
    }
}
