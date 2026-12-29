using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Mailer.Contracts;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0273: local PostgreSQL tenant/app-scoped delivery event reader.
/// Exercises bound parameters, stable (occurred_at, event_id) ordering across tied timestamps,
/// bounded keyset pagination across page boundaries, tenant/app isolation for foreign IDs,
/// exclusion of quarantined evidence, and masking of sensitive/provider metadata.
/// Runs on the pre-provisioned shared PostgreSQL test container; no live mail or SES.
/// </summary>
public sealed class EventQueryTests : IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private static readonly TenantId Acme = TenantId.Create("acme");
    private static readonly TenantId Globex = TenantId.Create("globex");
    private static readonly AppId Billing = AppId.Create("billing");
    private static readonly AppId Alerts = AppId.Create("alerts");

    private readonly EventQueryFixture _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Fact]
    public async Task ReadAsync_Enforces_Tenant_And_App_Isolation_And_Returns_Empty_For_Foreign_Ids()
    {
        var acmeBillingMsg = Guid.NewGuid();
        var acmeBillingRcpt = Guid.NewGuid();
        var acmeAlertsMsg = Guid.NewGuid();
        var acmeAlertsRcpt = Guid.NewGuid();
        var globexBillingMsg = Guid.NewGuid();
        var globexBillingRcpt = Guid.NewGuid();

        await _fixture.SeedScopeAsync("acme", "billing", "transactional", acmeBillingMsg, acmeBillingRcpt, "alice@invalid.test");
        await _fixture.SeedScopeAsync("acme", "alerts", "transactional", acmeAlertsMsg, acmeAlertsRcpt, "bob@invalid.test");
        await _fixture.SeedScopeAsync("globex", "billing", "transactional", globexBillingMsg, globexBillingRcpt, "carol@invalid.test");

        await _fixture.InsertEventAsync("evt_acme_billing", "acme", acmeBillingMsg, acmeBillingRcpt, BaseTime, DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("evt_acme_alerts", "acme", acmeAlertsMsg, acmeAlertsRcpt, BaseTime.AddSeconds(1), DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("evt_globex_billing", "globex", globexBillingMsg, globexBillingRcpt, BaseTime.AddSeconds(2), DeliveryEventType.Queued);

        await using var context = _fixture.CreateContext();
        var reader = new EventQueryReader(context);

        var acmeBillingPage = await reader.ReadAsync(EventQuery.Create(Acme, Billing));
        var onlyItem = Assert.Single(acmeBillingPage.Items);
        Assert.Equal("evt_acme_billing", onlyItem.EventId);
        Assert.Equal(acmeBillingMsg, onlyItem.MessageId);
        Assert.Equal(acmeBillingRcpt, onlyItem.RecipientId);
        Assert.False(acmeBillingPage.HasMore);
        Assert.Null(acmeBillingPage.NextCursor);

        // Foreign tenant message ID, foreign app message ID, foreign recipient ID, and missing ID all return empty.
        var foreignTenantMsgPage = await reader.ReadAsync(EventQuery.Create(Acme, Billing, messageId: globexBillingMsg));
        Assert.Empty(foreignTenantMsgPage.Items);
        Assert.False(foreignTenantMsgPage.HasMore);
        Assert.Null(foreignTenantMsgPage.NextCursor);

        var foreignAppMsgPage = await reader.ReadAsync(EventQuery.Create(Acme, Billing, messageId: acmeAlertsMsg));
        Assert.Empty(foreignAppMsgPage.Items);

        var foreignRecipientPage = await reader.ReadAsync(EventQuery.Create(Acme, Billing, recipientId: globexBillingRcpt));
        Assert.Empty(foreignRecipientPage.Items);

        var missingMsgPage = await reader.ReadAsync(EventQuery.Create(Acme, Billing, messageId: Guid.NewGuid()));
        Assert.Empty(missingMsgPage.Items);
    }

    [Fact]
    public async Task ReadAsync_Orders_Tied_Timestamps_Deterministically_And_Paginates_Page_Boundaries()
    {
        var msgId = Guid.NewGuid();
        var rcptId = Guid.NewGuid();
        await _fixture.SeedScopeAsync("acme", "billing", "transactional", msgId, rcptId, "alice@invalid.test");

        var tiedPlusTwo = BaseTime.ToOffset(TimeSpan.FromHours(2));
        var tiedMinusFour = BaseTime.ToOffset(TimeSpan.FromHours(-4));

        // Insert out of order, with 5 tied timestamps (across different UTC offsets) + earlier + later.
        await _fixture.InsertEventAsync("evt_05", "acme", msgId, rcptId, tiedPlusTwo, DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("evt_02", "acme", msgId, rcptId, BaseTime, DeliveryEventType.Leased);
        await _fixture.InsertEventAsync("evt_07_later", "acme", msgId, rcptId, BaseTime.AddSeconds(10), DeliveryEventType.RemoteAccepted, DeliveryProvenanceClass.TransportRemote);
        await _fixture.InsertEventAsync("evt_04", "acme", msgId, rcptId, tiedMinusFour, DeliveryEventType.AcceptedByTransport, attemptId: Guid.NewGuid());
        await _fixture.InsertEventAsync("evt_00_early", "acme", msgId, rcptId, BaseTime.AddSeconds(-10), DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("evt_01", "acme", msgId, rcptId, tiedPlusTwo, DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("evt_03", "acme", msgId, rcptId, BaseTime, DeliveryEventType.Leased);

        await using var context = _fixture.CreateContext();
        var reader = new EventQueryReader(context);

        var collected = new List<DeliveryEventQueryRow>();
        string? cursor = null;
        int pageCount = 0;

        do
        {
            var page = await reader.ReadAsync(EventQuery.Create(Acme, Billing, messageId: msgId, cursorToken: cursor, limit: 2));
            pageCount++;
            Assert.Equal(2, page.Limit);
            Assert.True(page.Items.Count <= 2);
            collected.AddRange(page.Items);
            cursor = page.NextCursor;

            if (page.HasMore)
            {
                Assert.NotNull(cursor);
            }
            else
            {
                Assert.Null(cursor);
            }
        }
        while (cursor is not null);

        Assert.Equal(4, pageCount);
        Assert.Equal(
            new[] { "evt_00_early", "evt_01", "evt_02", "evt_03", "evt_04", "evt_05", "evt_07_later" },
            collected.Select(row => row.EventId).ToArray());

        // Advancing past the last item returns an empty terminal page.
        var lastCursor = EventQueryCursor.Create(collected[^1].OccurredAt, collected[^1].EventId).Encode();
        var pastEnd = await reader.ReadAsync(EventQuery.Create(Acme, Billing, messageId: msgId, cursorToken: lastCursor, limit: 2));
        Assert.Empty(pastEnd.Items);
        Assert.False(pastEnd.HasMore);
        Assert.Null(pastEnd.NextCursor);
    }

    [Fact]
    public async Task ReadAsync_Excludes_Quarantined_Events_And_Masks_Sensitive_Metadata()
    {
        var msgId = Guid.NewGuid();
        var rcptId = Guid.NewGuid();
        await _fixture.SeedScopeAsync("acme", "billing", "transactional", msgId, rcptId, "secret-recipient@invalid.test");

        await _fixture.InsertEventAsync(
            "evt_applied",
            "acme",
            msgId,
            rcptId,
            BaseTime,
            DeliveryEventType.Bounce,
            DeliveryProvenanceClass.TransportRemote,
            sourceNamespace: "ses-prod-secret-ns",
            sourceEventId: "ses-msg-secret-id-999",
            routeVersionId: "route-secret-v42",
            rawEventRef: "s3://internal-bucket/raw/secret.json");

        await _fixture.InsertEventAsync(
            "evt_quarantined",
            "acme",
            msgId,
            rcptId,
            BaseTime.AddSeconds(1),
            DeliveryEventType.Complaint,
            DeliveryProvenanceClass.TransportRemote,
            quarantined: true,
            quarantineReason: DeliveryQuarantineReasons.UnmatchedCorrelation,
            sourceNamespace: "untrusted-ns",
            sourceEventId: "forged-evt-1");

        await using var context = _fixture.CreateContext();
        var reader = new EventQueryReader(context);

        var page = await reader.ReadAsync(EventQuery.Create(Acme, Billing, messageId: msgId));
        var item = Assert.Single(page.Items);
        Assert.Equal("evt_applied", item.EventId);
        Assert.Equal("transactional", item.StreamId);
        Assert.Equal(DeliveryEventType.Bounce, item.Type);
        Assert.Equal(DeliveryProvenanceClass.TransportRemote, item.ProvenanceClass);

        var json = JsonSerializer.Serialize(page);
        Assert.DoesNotContain("secret-recipient@invalid.test", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ses-prod-secret-ns", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ses-msg-secret-id-999", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("route-secret-v42", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("s3://internal-bucket", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unmatched_correlation", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadAsync_Filters_By_Recipient_And_Safely_Binds_Special_Characters()
    {
        var msgId = Guid.NewGuid();
        var rcpt1 = Guid.NewGuid();
        var rcpt2 = Guid.NewGuid();
        await _fixture.SeedScopeAsync("acme", "billing", "transactional", msgId, rcpt1, "alice@invalid.test", sequence: 0);
        await _fixture.SeedRecipientAsync(msgId, rcpt2, "bob@invalid.test", sequence: 1);

        const string specialEventId = "evt'--;\"\\";
        await _fixture.InsertEventAsync(specialEventId, "acme", msgId, rcpt1, BaseTime, DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("evt_rcpt2", "acme", msgId, rcpt2, BaseTime, DeliveryEventType.Queued);

        await using var context = _fixture.CreateContext();
        var reader = new EventQueryReader(context);

        var rcpt1Page = await reader.ReadAsync(EventQuery.Create(Acme, Billing, recipientId: rcpt1, limit: 1));
        var item = Assert.Single(rcpt1Page.Items);
        Assert.Equal(specialEventId, item.EventId);
        Assert.False(rcpt1Page.HasMore);

        // Cursor containing special characters in eventId round-trips safely via bound parameters.
        var cursorToken = EventQueryCursor.Create(BaseTime.AddSeconds(-1), specialEventId).Encode();
        var afterCursorPage = await reader.ReadAsync(EventQuery.Create(Acme, Billing, messageId: msgId, cursorToken: cursorToken));
        Assert.Equal(2, afterCursorPage.Items.Count);
    }

    [Fact]
    public void EventQuery_Create_Validates_Bounds_And_Malformed_Cursors()
    {
        Assert.Throws<ArgumentException>(() => EventQuery.Create(default, Billing));
        Assert.Throws<ArgumentException>(() => EventQuery.Create(Acme, default));
        Assert.Throws<ArgumentException>(() => EventQuery.Create(Acme, Billing, messageId: Guid.Empty));
        Assert.Throws<ArgumentException>(() => EventQuery.Create(Acme, Billing, recipientId: Guid.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => EventQuery.Create(Acme, Billing, limit: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => EventQuery.Create(Acme, Billing, limit: EventQueryReader.MaxPageSize + 1));
        Assert.Throws<ArgumentException>(() => EventQuery.Create(Acme, Billing, cursorToken: string.Empty));
        Assert.Throws<ArgumentException>(() => EventQuery.Create(Acme, Billing, cursorToken: "not-a-valid-cursor!"));

        var defaulted = EventQuery.Create(Acme, Billing);
        Assert.Equal(EventQueryReader.DefaultPageSize, defaulted.Limit);
    }

    private sealed class EventQueryFixture : IAsyncLifetime
    {
        private PostgresFixture _pg = null!;
        private string _connectionString = string.Empty;
        private readonly HashSet<string> _seededTenants = new(StringComparer.Ordinal);
        private readonly HashSet<(string, string)> _seededApps = new();
        private readonly HashSet<(string, string, string)> _seededStreams = new();

        public async Task InitializeAsync()
        {
            _pg = await PostgresFixture.StartAsync();
            var database = $"mailer_event_query_{Guid.NewGuid():N}";
            _connectionString = new NpgsqlConnectionStringBuilder(_pg.ConnectionString)
            {
                Database = database
            }.ConnectionString;

            await ExecuteAdminAsync($"CREATE DATABASE \"{database}\";");
            await ExecuteAsync(ReadMigration("001_tenancy.sql"));
            await ExecuteAsync(ReadMigration("002_credentials.sql"));
            await ExecuteAsync(ReadMigration("003_intake.sql"));
            await ExecuteAsync(ReadMigration("004_quota.sql"));
            await ExecuteAsync(ReadMigration("005_attempt_lease.sql"));
            await ExecuteAsync(ReadMigration("006_templates.sql"));
            await ExecuteAsync(ReadMigration("007_outbox_claim_fence.sql"));
            await ExecuteAsync(ReadMigration("007_events.sql"));
        }

        public async Task DisposeAsync()
        {
            try
            {
                var dbName = new NpgsqlConnectionStringBuilder(_connectionString).Database;
                if (!string.IsNullOrWhiteSpace(dbName))
                {
                    await ExecuteAdminAsync($"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE)");
                }
            }
            catch (PostgresException)
            {
            }

            await _pg.DisposeAsync();
        }

        public MailerDbContext CreateContext() =>
            new(new DbContextOptionsBuilder<MailerDbContext>().UseNpgsql(_connectionString).Options);

        public async Task SeedScopeAsync(
            string tenantId,
            string appId,
            string streamId,
            Guid messageId,
            Guid recipientId,
            string address,
            int sequence = 0)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();

            if (_seededTenants.Add(tenantId))
            {
                await using var cmd = new NpgsqlCommand(
                    "INSERT INTO mailer_tenants (tenant_id, created_at) VALUES (@t, now())", conn);
                cmd.Parameters.AddWithValue("t", tenantId);
                await cmd.ExecuteNonQueryAsync();
            }

            if (_seededApps.Add((tenantId, appId)))
            {
                await using var cmd = new NpgsqlCommand(
                    "INSERT INTO mailer_applications (tenant_id, app_id, created_at) VALUES (@t, @a, now())", conn);
                cmd.Parameters.AddWithValue("t", tenantId);
                cmd.Parameters.AddWithValue("a", appId);
                await cmd.ExecuteNonQueryAsync();
            }

            if (_seededStreams.Add((tenantId, appId, streamId)))
            {
                await using var cmd = new NpgsqlCommand(
                    "INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) VALUES (@t, @a, @s, now())", conn);
                cmd.Parameters.AddWithValue("t", tenantId);
                cmd.Parameters.AddWithValue("a", appId);
                cmd.Parameters.AddWithValue("s", streamId);
                await cmd.ExecuteNonQueryAsync();
            }

            await using (var msgCmd = new NpgsqlCommand("""
                INSERT INTO mailer_messages
                    (id, tenant_id, app_id, stream_id, template_id, template_version, content_hash, variables, expires_at, created_at)
                VALUES (@id, @t, @a, @s, 'welcome', 1, repeat('a', 64), '{}', now() + interval '1 day', now())
                """, conn))
            {
                msgCmd.Parameters.AddWithValue("id", messageId);
                msgCmd.Parameters.AddWithValue("t", tenantId);
                msgCmd.Parameters.AddWithValue("a", appId);
                msgCmd.Parameters.AddWithValue("s", streamId);
                await msgCmd.ExecuteNonQueryAsync();
            }

            await SeedRecipientAsync(messageId, recipientId, address, sequence);
        }

        public async Task SeedRecipientAsync(Guid messageId, Guid recipientId, string address, int sequence)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO mailer_recipients (id, message_id, sequence, address, created_at)
                VALUES (@id, @msgId, @seq, @addr, now())
                """, conn);
            cmd.Parameters.AddWithValue("id", recipientId);
            cmd.Parameters.AddWithValue("msgId", messageId);
            cmd.Parameters.AddWithValue("seq", sequence);
            cmd.Parameters.AddWithValue("addr", address);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task InsertEventAsync(
            string eventId,
            string tenantId,
            Guid messageId,
            Guid recipientId,
            DateTimeOffset occurredAt,
            DeliveryEventType type,
            DeliveryProvenanceClass provenance = DeliveryProvenanceClass.ServerObserved,
            Guid? attemptId = null,
            bool quarantined = false,
            string? quarantineReason = null,
            string sourceNamespace = "test-source",
            string? sourceEventId = null,
            string routeVersionId = "route-1",
            string? rawEventRef = null)
        {
            var deliveryEvent = new DeliveryEvent
            {
                EventId = eventId,
                SchemaVersion = DeliveryEventSchemaVersion.Value,
                TenantId = tenantId,
                MessageId = messageId.ToString(),
                RecipientId = recipientId.ToString(),
                AttemptId = quarantined ? null : attemptId?.ToString(),
                RouteVersionId = routeVersionId,
                Type = type,
                OccurredAt = occurredAt,
                ObservedAt = occurredAt.AddMinutes(1),
                ProvenanceClass = provenance,
                SourceNamespace = sourceNamespace,
                SourceEventId = sourceEventId ?? $"src-{Guid.NewGuid():N}",
                Quarantined = quarantined,
                QuarantineReason = quarantined ? quarantineReason : null,
                RawEventRef = rawEventRef
            };

            var row = DeliveryEventRow.CreateRow(deliveryEvent, occurredAt.AddMinutes(1));
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO mailer_delivery_events
                    (id, event_id, schema_version, tenant_id, message_id, recipient_id, attempt_id,
                     route_version_id, event_type, occurred_at, observed_at, provenance_class,
                     source_namespace, source_event_id, quarantined, quarantine_reason, raw_event_ref, created_at)
                VALUES
                    (@id, @eventId, @schemaVersion, @tenantId, @messageId, @recipientId, @attemptId,
                     @routeVersionId, @eventType, @occurredAt, @observedAt, @provenanceClass,
                     @sourceNamespace, @sourceEventId, @quarantined, @quarantineReason, @rawEventRef, @createdAt)
                """, conn);
            cmd.Parameters.AddWithValue("id", row.Id);
            cmd.Parameters.AddWithValue("eventId", row.EventId);
            cmd.Parameters.AddWithValue("schemaVersion", row.SchemaVersion);
            cmd.Parameters.AddWithValue("tenantId", row.TenantId);
            cmd.Parameters.AddWithValue("messageId", row.MessageId);
            cmd.Parameters.AddWithValue("recipientId", row.RecipientId);
            cmd.Parameters.AddWithValue("attemptId", (object?)row.AttemptId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("routeVersionId", row.RouteVersionId);
            cmd.Parameters.AddWithValue("eventType", (int)row.Type);
            cmd.Parameters.AddWithValue("occurredAt", row.OccurredAt.ToUniversalTime());
            cmd.Parameters.AddWithValue("observedAt", row.ObservedAt.ToUniversalTime());
            cmd.Parameters.AddWithValue("provenanceClass", (int)row.ProvenanceClass);
            cmd.Parameters.AddWithValue("sourceNamespace", row.SourceNamespace);
            cmd.Parameters.AddWithValue("sourceEventId", row.SourceEventId);
            cmd.Parameters.AddWithValue("quarantined", row.Quarantined);
            cmd.Parameters.AddWithValue("quarantineReason", (object?)row.QuarantineReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("rawEventRef", (object?)row.RawEventRef ?? DBNull.Value);
            cmd.Parameters.AddWithValue("createdAt", row.CreatedAt.ToUniversalTime());
            await cmd.ExecuteNonQueryAsync();
        }

        private async Task ExecuteAsync(string sql)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        private async Task ExecuteAdminAsync(string sql)
        {
            await using var conn = new NpgsqlConnection(
                new NpgsqlConnectionStringBuilder(_connectionString) { Database = "postgres" }.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        private static string ReadMigration(string fileName)
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, "services/mailer/src/Mailer.Persistence.PostgreSql/Migrations", fileName);
                if (File.Exists(candidate))
                {
                    return File.ReadAllText(candidate);
                }
            }

            throw new InvalidOperationException($"Could not locate {fileName} above the test output.");
        }
    }
}
