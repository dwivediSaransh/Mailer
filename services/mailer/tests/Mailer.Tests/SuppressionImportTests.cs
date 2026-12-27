using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Suppression;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused positive and negative coverage for <see cref="SuppressionImportService"/>:
/// row-level validation errors, scope/hash deduplication, authorized deletion with
/// documented reason, and non-overridable global and complaint suppression retention.
/// </summary>
public sealed class SuppressionImportTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);

    private static readonly TenantId AcmeTenant = TenantId.Create("acme");
    private static readonly TenantId GlobexTenant = TenantId.Create("globex");
    private static readonly AppId BillingApp = AppId.Create("billing");
    private static readonly AppId ReportsApp = AppId.Create("reports");
    private static readonly StreamId TransactionalStream = StreamId.Create("transactional");
    private static readonly StreamId MarketingStream = StreamId.Create("marketing");

    private static readonly Scope AcmeBillingTransactional = Scope.Create(AcmeTenant, BillingApp, TransactionalStream);
    private static readonly Scope AcmeBillingMarketing = Scope.Create(AcmeTenant, BillingApp, MarketingStream);
    private static readonly Scope GlobexBillingTransactional = Scope.Create(GlobexTenant, BillingApp, TransactionalStream);

    [Fact]
    public async Task ImportCsvAsync_Records_Row_Errors_And_Inserts_Valid_Rows_With_Masked_PII()
    {
        var store = new InMemorySuppressionImportStore();
        var service = new SuppressionImportService(store, new FixedTimeProvider(BaseTime));

        var csv = string.Join("\r\n",
        [
            "recipient,reason,scope_kind,tenant_id,app_id,stream_id",
            "alice@example.invalid,invalid_recipient,stream,acme,billing,transactional",
            "not-an-email,invalid_recipient,stream,acme,billing,transactional",
            "bob@example.invalid,mailbox_full,stream,acme,billing,transactional",
            "carol@example.invalid,complaint,global,,,",
            "dave@example.invalid,invalid_recipient,stream,globex,billing,transactional",
            "only-one-column",
            "eve@example.invalid,complaint,tenant,acme,,"
        ]);

        var result = await service.ImportCsvAsync(AcmeBillingTransactional, csv);

        Assert.Equal("acme/billing/transactional", result.Scope);
        Assert.False(string.IsNullOrWhiteSpace(result.ImportHash));
        Assert.Equal(7, result.TotalRows);
        Assert.Equal(2, result.InsertedCount);
        Assert.Equal(0, result.DeduplicatedCount);
        Assert.Equal(5, result.ErrorCount);

        Assert.Collection(
            result.Errors,
            err =>
            {
                Assert.Equal(3, err.RowNumber);
                Assert.Equal("invalid_recipient", err.Code);
                Assert.Null(err.MaskedRecipient);
            },
            err =>
            {
                Assert.Equal(4, err.RowNumber);
                Assert.Equal("invalid_reason", err.Code);
                Assert.Equal("b*b@example.invalid", err.MaskedRecipient);
            },
            err =>
            {
                Assert.Equal(5, err.RowNumber);
                Assert.Equal("global_scope_forbidden", err.Code);
                Assert.Equal("c***l@example.invalid", err.MaskedRecipient);
            },
            err =>
            {
                Assert.Equal(6, err.RowNumber);
                Assert.Equal("forbidden_scope", err.Code);
                Assert.Equal("d**e@example.invalid", err.MaskedRecipient);
            },
            err =>
            {
                Assert.Equal(7, err.RowNumber);
                Assert.Equal("invalid_column_count", err.Code);
                Assert.Null(err.MaskedRecipient);
            });

        Assert.All(result.Errors, err =>
        {
            Assert.DoesNotContain("bob@example.invalid", err.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("carol@example.invalid", err.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("dave@example.invalid", err.Message, StringComparison.OrdinalIgnoreCase);
        });

        var persisted = await store.ListAsync(AcmeBillingTransactional);
        Assert.Equal(2, persisted.Count);
        Assert.Contains(persisted, r => r.Recipient == "alice@example.invalid" && r.ScopeKind == SuppressionScopeKind.Stream);
        Assert.Contains(persisted, r => r.Recipient == "eve@example.invalid" && r.ScopeKind == SuppressionScopeKind.Tenant);
    }

    [Fact]
    public async Task ImportCsvAsync_Deduplicates_By_Scope_And_Recipient_Hash_Across_Batch_And_Store()
    {
        var store = new InMemorySuppressionImportStore();
        var existing = SuppressionRecord.Create(
            AcmeBillingTransactional,
            "existing@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "evt-1",
            BaseTime.AddMinutes(-5));
        await store.AddRangeAsync([existing]);

        var service = new SuppressionImportService(store, new FixedTimeProvider(BaseTime));

        var csv = string.Join("\n",
        [
            "recipient,reason,scope_kind",
            "EXISTING@example.invalid,invalid_recipient,stream",
            "new.user@example.invalid,invalid_recipient,stream",
            "New.User@example.invalid,invalid_recipient,stream",
            "new.user@example.invalid,invalid_recipient,app"
        ]);

        var result = await service.ImportCsvAsync(AcmeBillingTransactional, csv);

        Assert.Equal(4, result.TotalRows);
        Assert.Equal(2, result.InsertedCount);
        Assert.Equal(2, result.DeduplicatedCount);
        Assert.Equal(0, result.ErrorCount);

        // Re-importing the exact same CSV is idempotent and inserts nothing new.
        var replay = await service.ImportCsvAsync(AcmeBillingTransactional, csv);
        Assert.Equal(result.ImportHash, replay.ImportHash);
        Assert.Equal(0, replay.InsertedCount);
        Assert.Equal(4, replay.DeduplicatedCount);
        Assert.Equal(0, replay.ErrorCount);

        // A different stream may still import its own stream-scoped suppression for the same recipient.
        var otherStreamCsv = "recipient,reason\nnew.user@example.invalid,invalid_recipient\n";
        var otherStreamResult = await service.ImportCsvAsync(AcmeBillingMarketing, otherStreamCsv);
        Assert.Equal(1, otherStreamResult.InsertedCount);
        Assert.Equal(0, otherStreamResult.DeduplicatedCount);
    }

    [Fact]
    public async Task DeleteAsync_Requires_Authorized_Actor_And_Documented_Reason()
    {
        var store = new InMemorySuppressionImportStore();
        var bounce = SuppressionRecord.Create(
            AcmeBillingTransactional,
            "bounce@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "evt-bounce-1",
            BaseTime.AddMinutes(-10));
        await store.AddRangeAsync([bounce]);

        var service = new SuppressionImportService(store, new FixedTimeProvider(BaseTime));

        var unauthorized = await service.DeleteAsync(
            AcmeBillingTransactional,
            bounce.Id,
            new SuppressionDeletionRequest("user-1", ["viewer"], "Customer asked to retry"));
        Assert.False(unauthorized.Allowed);
        Assert.False(unauthorized.Deleted);
        Assert.Equal(SuppressionImportService.UnauthorizedActorCode, unauthorized.Code);

        var missingReason = await service.DeleteAsync(
            AcmeBillingTransactional,
            bounce.Id,
            new SuppressionDeletionRequest("op-1", ["operator"], "  no  "));
        Assert.False(missingReason.Allowed);
        Assert.False(missingReason.Deleted);
        Assert.Equal(SuppressionImportService.MissingDeletionReasonCode, missingReason.Code);

        var foreignScope = await service.DeleteAsync(
            GlobexBillingTransactional,
            bounce.Id,
            new SuppressionDeletionRequest("op-1", ["suppression_admin"], "Verified valid mailbox"));
        Assert.False(foreignScope.Allowed);
        Assert.False(foreignScope.Deleted);
        Assert.Equal(SuppressionImportService.NotFoundOrOutOfScopeCode, foreignScope.Code);

        var authorized = await service.DeleteAsync(
            AcmeBillingTransactional,
            bounce.Id,
            new SuppressionDeletionRequest("op-1", ["suppression_admin"], "Verified valid mailbox with customer support ticket #42"));
        Assert.True(authorized.Allowed);
        Assert.True(authorized.Deleted);
        Assert.Equal(SuppressionImportService.DeletedCode, authorized.Code);
        Assert.NotNull(authorized.Audit);
        Assert.Equal("op-1", authorized.Audit!.ActorId);
        Assert.Equal(BaseTime, authorized.Audit.DeletedAt);
        Assert.Null(await store.FindByIdAsync(bounce.Id, AcmeBillingTransactional));
        Assert.Single(store.Audits);
    }

    [Fact]
    public async Task DeleteAsync_Retains_Global_And_Complaint_Suppressions_Even_For_Authorized_Actors()
    {
        var store = new InMemorySuppressionImportStore();
        var complaint = SuppressionRecord.Create(
            AcmeBillingTransactional,
            "complainer@example.invalid",
            SuppressionReason.Complaint,
            "feedback.local",
            "evt-complaint-1",
            BaseTime.AddMinutes(-10));
        var globalHold = SuppressionRecord.CreateGlobal(
            "global.hold@example.invalid",
            SuppressionReason.InvalidRecipient,
            BaseTime.AddMinutes(-10));

        await store.AddRangeAsync([complaint, globalHold]);
        var service = new SuppressionImportService(store, new FixedTimeProvider(BaseTime));

        var complaintResult = await service.DeleteAsync(
            AcmeBillingTransactional,
            complaint.Id,
            new SuppressionDeletionRequest("admin-1", ["compliance_admin"], "Attempting override for confirmed complaint"));
        Assert.False(complaintResult.Allowed);
        Assert.False(complaintResult.Deleted);
        Assert.Equal(SuppressionImportService.ComplaintDeletionForbiddenCode, complaintResult.Code);
        Assert.NotNull(await store.FindByIdAsync(complaint.Id, AcmeBillingTransactional));

        var globalResult = await service.DeleteAsync(
            AcmeBillingTransactional,
            globalHold.Id,
            new SuppressionDeletionRequest("admin-1", ["suppression_admin"], "Attempting tenant deletion of global hold"));
        Assert.False(globalResult.Allowed);
        Assert.False(globalResult.Deleted);
        Assert.Equal(SuppressionImportService.GlobalDeletionForbiddenCode, globalResult.Code);
        Assert.NotNull(await store.FindByIdAsync(globalHold.Id, AcmeBillingTransactional));
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _utcNow;

        public FixedTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class InMemorySuppressionImportStore : ISuppressionImportStore
    {
        private readonly List<SuppressionRecord> _records = new();
        public List<SuppressionDeletionAudit> Audits { get; } = new();

        public Task<IReadOnlyList<SuppressionRecord>> ListAsync(
            Scope scope,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<SuppressionRecord> matching = _records
                .Where(r => r.AppliesTo(scope))
                .ToList();
            return Task.FromResult(matching);
        }

        public Task<SuppressionRecord?> FindByIdAsync(
            Guid id,
            Scope scope,
            CancellationToken cancellationToken = default)
        {
            var found = _records.FirstOrDefault(r => r.Id == id && r.AppliesTo(scope));
            return Task.FromResult(found);
        }

        public Task AddRangeAsync(
            IReadOnlyList<SuppressionRecord> records,
            CancellationToken cancellationToken = default)
        {
            _records.AddRange(records);
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(
            Guid id,
            Scope scope,
            SuppressionDeletionAudit audit,
            CancellationToken cancellationToken = default)
        {
            var index = _records.FindIndex(r => r.Id == id && r.AppliesTo(scope));
            if (index < 0)
            {
                return Task.FromResult(false);
            }

            _records.RemoveAt(index);
            Audits.Add(audit);
            return Task.FromResult(true);
        }
    }
}

/// <summary>
/// PostgreSQL fixture-backed integration tests for <see cref="SuppressionStore"/> import
/// deduplication, atomic deletion with audit, and complaint/global retention using
/// test-composed <see cref="ISuppressionImportStore"/>.
/// </summary>
public sealed class PostgresSuppressionImportTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 27, 11, 0, 0, TimeSpan.Zero);

    private static readonly TenantId AcmeTenant = TenantId.Create("acme");
    private static readonly TenantId GlobexTenant = TenantId.Create("globex");
    private static readonly AppId BillingApp = AppId.Create("billing");
    private static readonly StreamId TransactionalStream = StreamId.Create("transactional");
    private static readonly StreamId MarketingStream = StreamId.Create("marketing");

    private static readonly Scope AcmeBillingTransactional = Scope.Create(AcmeTenant, BillingApp, TransactionalStream);
    private static readonly Scope AcmeBillingMarketing = Scope.Create(AcmeTenant, BillingApp, MarketingStream);
    private static readonly Scope GlobexBillingTransactional = Scope.Create(GlobexTenant, BillingApp, TransactionalStream);

    private readonly IntakeMigrationFixture _fixture;

    public PostgresSuppressionImportTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        if (!await TableExistsAsync("mailer_suppressions"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("008_suppression.sql"));
        }

        if (!await TableExistsAsync("mailer_suppression_import_dedupe")
            || !await TableExistsAsync("mailer_suppression_deletion_audits"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("017_suppression_mutations.sql"));
        }

        await _fixture.ExecuteAsync(
            """
            INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) VALUES
                ('acme', 'billing', 'marketing', now())
            ON CONFLICT DO NOTHING;
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ImportCsvAsync_Deduplicates_Same_Scope_Retries_And_Isolates_Distinct_Scopes()
    {
        var storeAdapter = new PostgresSuppressionImportStore(_fixture);
        var service = new SuppressionImportService(storeAdapter, new FixedTimeProvider(BaseTime));

        var initialCsv = string.Join("\n",
        [
            "recipient,reason,scope_kind",
            "retry.user@example.invalid,invalid_recipient,stream",
            "tenant.user@example.invalid,invalid_recipient,tenant"
        ]);

        var first = await service.ImportCsvAsync(AcmeBillingTransactional, initialCsv);
        Assert.Equal(2, first.InsertedCount);
        Assert.Equal(0, first.DeduplicatedCount);
        Assert.Equal(0, first.ErrorCount);

        // Exact retry in the same scope is deduplicated.
        var exactRetry = await service.ImportCsvAsync(AcmeBillingTransactional, initialCsv);
        Assert.Equal(0, exactRetry.InsertedCount);
        Assert.Equal(2, exactRetry.DeduplicatedCount);

        // Different CSV payload (different importHash/source_event_id) for the same scope+recipient
        // is still deduplicated both by service and by the persistent dedupe table.
        var differentPayloadRetry = "recipient,reason,scope_kind\nRETRY.USER@example.invalid,invalid_recipient,stream\n";
        var secondRetry = await service.ImportCsvAsync(AcmeBillingTransactional, differentPayloadRetry);
        Assert.Equal(0, secondRetry.InsertedCount);
        Assert.Equal(1, secondRetry.DeduplicatedCount);

        // Direct store retry with a fresh source_event_id is also blocked by ux_mailer_suppression_import_dedupe_hash.
        await using (var context = _fixture.CreateContext())
        {
            var store = new SuppressionStore(context);
            var duplicateRecord = SuppressionRecord.Create(
                AcmeBillingTransactional,
                "retry.user@example.invalid",
                SuppressionReason.InvalidRecipient,
                "manual_retry",
                "evt-manual-retry-1",
                BaseTime.AddMinutes(1));
            var directInserted = await store.AddImportRangeAsync([duplicateRecord]);
            Assert.Equal(0, directInserted);
        }

        // Distinct stream and distinct tenant scopes may each import the same recipient.
        var marketingImport = await service.ImportCsvAsync(
            AcmeBillingMarketing,
            "recipient,reason,scope_kind\nretry.user@example.invalid,invalid_recipient,stream\n");
        Assert.Equal(1, marketingImport.InsertedCount);
        Assert.Equal(0, marketingImport.DeduplicatedCount);

        var globexImport = await service.ImportCsvAsync(
            GlobexBillingTransactional,
            "recipient,reason,scope_kind\nretry.user@example.invalid,invalid_recipient,stream\n");
        Assert.Equal(1, globexImport.InsertedCount);
        Assert.Equal(0, globexImport.DeduplicatedCount);

        var dedupeRowCount = await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_suppression_import_dedupe;");
        Assert.Equal(4L, dedupeRowCount);
    }

    [Fact]
    public async Task DeleteAsync_Atomically_Deletes_With_Audit_And_Retains_Complaint_And_Global_Rows()
    {
        var storeAdapter = new PostgresSuppressionImportStore(_fixture);
        var service = new SuppressionImportService(storeAdapter, new FixedTimeProvider(BaseTime));

        var import = await service.ImportCsvAsync(
            AcmeBillingTransactional,
            string.Join("\n",
            [
                "recipient,reason,scope_kind",
                "deletable.bounce@example.invalid,invalid_recipient,stream",
                "retained.complaint@example.invalid,complaint,stream"
            ]));
        Assert.Equal(2, import.InsertedCount);

        var bounce = Assert.Single(import.InsertedRecords, r => r.Reason == SuppressionReason.InvalidRecipient);
        var complaint = Assert.Single(import.InsertedRecords, r => r.Reason == SuppressionReason.Complaint);

        var globalHold = SuppressionRecord.CreateGlobal(
            "retained.global@example.invalid",
            SuppressionReason.InvalidRecipient,
            BaseTime.AddMinutes(-5));
        await using (var seedContext = _fixture.CreateContext())
        {
            var seedStore = new SuppressionStore(seedContext);
            var write = await seedStore.RecordAsync(globalHold);
            Assert.Equal(SuppressionWriteStatus.Recorded, write.Status);
        }

        // Foreign scope and unauthorized actor cannot delete.
        var foreignAttempt = await service.DeleteAsync(
            GlobexBillingTransactional,
            bounce.Id,
            new SuppressionDeletionRequest("op-1", ["suppression_admin"], "Valid bounce override reason"));
        Assert.False(foreignAttempt.Deleted);
        Assert.Equal(SuppressionImportService.NotFoundOrOutOfScopeCode, foreignAttempt.Code);

        // Authorized deletion removes suppression, cascades dedupe row, and writes audit atomically.
        var deleted = await service.DeleteAsync(
            AcmeBillingTransactional,
            bounce.Id,
            new SuppressionDeletionRequest("op-1", ["suppression_admin"], "Customer verified mailbox recovery"));
        Assert.True(deleted.Allowed);
        Assert.True(deleted.Deleted);
        Assert.Equal(SuppressionImportService.DeletedCode, deleted.Code);
        Assert.Null(await storeAdapter.FindByIdAsync(bounce.Id, AcmeBillingTransactional));

        var dedupeRemaining = await _fixture.ScalarAsync<long>(
            $"SELECT count(*) FROM mailer_suppression_import_dedupe WHERE suppression_id = '{bounce.Id}';");
        Assert.Equal(0L, dedupeRemaining);

        await using (var verifyContext = _fixture.CreateContext())
        {
            var verifyStore = new SuppressionStore(verifyContext);
            var audits = await verifyStore.ListDeletionAuditsAsync(AcmeBillingTransactional);
            var audit = Assert.Single(audits);
            Assert.Equal(bounce.Id, audit.SuppressionId);
            Assert.Equal("op-1", audit.ActorId);
            Assert.Equal("Customer verified mailbox recovery", audit.DeletionReason);
            Assert.Equal(BaseTime, audit.DeletedAt);
            Assert.Equal(64, audit.RecipientHash.Length);

            // Direct store deletion must also retain complaint and global rows without writing audits.
            Assert.False(await verifyStore.DeleteAsync(
                complaint.Id,
                AcmeBillingTransactional,
                "op-1",
                "Direct store attempt on complaint",
                BaseTime.AddMinutes(1)));
            Assert.False(await verifyStore.DeleteAsync(
                globalHold.Id,
                AcmeBillingTransactional,
                "op-1",
                "Direct store attempt on global hold",
                BaseTime.AddMinutes(1)));

            Assert.NotNull(await verifyStore.FindByIdAsync(complaint.Id, AcmeBillingTransactional));
            Assert.Null(await verifyStore.FindByIdAsync(globalHold.Id, AcmeBillingTransactional));
            var globalEnforcement = await verifyStore.IsSuppressedAsync(
                AcmeBillingTransactional,
                globalHold.Recipient);
            Assert.True(globalEnforcement.IsSuppressed);
            Assert.Contains(
                globalEnforcement.Matches,
                m => m.Id == globalHold.Id && m.ScopeKind == SuppressionScopeKind.Global);
            Assert.Single(await verifyStore.ListDeletionAuditsAsync(AcmeBillingTransactional));
        }

        // Service-level deletion refuses complaint rows and treats hidden global rows as out-of-scope.
        var complaintDelete = await service.DeleteAsync(
            AcmeBillingTransactional,
            complaint.Id,
            new SuppressionDeletionRequest("op-1", ["compliance_admin"], "Attempting complaint override"));
        Assert.False(complaintDelete.Deleted);
        Assert.Equal(SuppressionImportService.ComplaintDeletionForbiddenCode, complaintDelete.Code);

        var globalDelete = await service.DeleteAsync(
            AcmeBillingTransactional,
            globalHold.Id,
            new SuppressionDeletionRequest("op-1", ["suppression_admin"], "Attempting global override"));
        Assert.False(globalDelete.Deleted);
        Assert.Equal(SuppressionImportService.NotFoundOrOutOfScopeCode, globalDelete.Code);

        await using (var finalContext = _fixture.CreateContext())
        {
            var finalStore = new SuppressionStore(finalContext);
            Assert.Single(await finalStore.ListDeletionAuditsAsync(AcmeBillingTransactional));
            var enforced = await finalStore.IsSuppressedAsync(
                GlobexBillingTransactional,
                globalHold.Recipient);
            Assert.True(enforced.IsSuppressed);
            Assert.Contains(
                enforced.Matches,
                m => m.Id == globalHold.Id && m.ScopeKind == SuppressionScopeKind.Global);
        }
    }

    private async Task<bool> TableExistsAsync(string tableName)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT to_regclass(@name) IS NOT NULL", connection);
        command.Parameters.AddWithValue("@name", tableName);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _utcNow;

        public FixedTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class PostgresSuppressionImportStore : ISuppressionImportStore
    {
        private readonly IntakeMigrationFixture _fixture;

        public PostgresSuppressionImportStore(IntakeMigrationFixture fixture) => _fixture = fixture;

        public async Task<IReadOnlyList<SuppressionRecord>> ListAsync(
            Scope scope,
            CancellationToken cancellationToken = default)
        {
            await using var context = _fixture.CreateContext();
            var store = new SuppressionStore(context);
            return await store.ListAsync(scope, SuppressionStore.DefaultQueryLimit, cancellationToken);
        }

        public async Task<SuppressionRecord?> FindByIdAsync(
            Guid id,
            Scope scope,
            CancellationToken cancellationToken = default)
        {
            await using var context = _fixture.CreateContext();
            var store = new SuppressionStore(context);
            return await store.FindByIdAsync(id, scope, cancellationToken);
        }

        public async Task AddRangeAsync(
            IReadOnlyList<SuppressionRecord> records,
            CancellationToken cancellationToken = default)
        {
            await using var context = _fixture.CreateContext();
            var store = new SuppressionStore(context);
            await store.AddImportRangeAsync(records, cancellationToken);
        }

        public async Task<bool> DeleteAsync(
            Guid id,
            Scope scope,
            SuppressionDeletionAudit audit,
            CancellationToken cancellationToken = default)
        {
            await using var context = _fixture.CreateContext();
            var store = new SuppressionStore(context);
            return await store.DeleteAsync(
                id,
                scope,
                audit.ActorId,
                audit.Reason,
                audit.DeletedAt,
                cancellationToken);
        }
    }
}
