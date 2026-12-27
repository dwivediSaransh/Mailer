using System;
using System.Linq;
using System.Threading.Tasks;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Mailer.Persistence.PostgreSql;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the recipient usage ledger (migration 012): unique recipient/event
/// metering, separated accepted/rejected/suppressed event and distinct-recipient counts,
/// identical and concurrent replay idempotency, changed-category/payload conflict detection,
/// tenancy isolation, malformed/default/unknown fact rejection, bounded time windows, and
/// rollback with no phantom rows. Runs on the existing isolated PostgreSQL fixture; no live mail.
/// </summary>
public sealed class UsageStoreTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private readonly IntakeMigrationFixture _fixture;

    public UsageStoreTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        if (!await TableExistsAsync("mailer_usage_facts"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("012_usage.sql"));
        }

        await _fixture.ExecuteAsync("TRUNCATE TABLE mailer_usage_facts;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Separates_Accepted_Rejected_Suppressed_And_Distinguishes_Events_From_Recipients()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        await using var context = _fixture.CreateContext();
        var store = new UsageStore(context);

        var r1Accepted1 = await store.RecordAsync(
            UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-001", "rcpt_alpha", UsageCategory.Accepted, "sha256:a1", BaseTime),
            BaseTime);
        var r1Accepted2 = await store.RecordAsync(
            UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-002", "rcpt_alpha", UsageCategory.Accepted, "sha256:a2", BaseTime.AddMinutes(1)),
            BaseTime.AddMinutes(1));
        var r1Rejected = await store.RecordAsync(
            UsageFact.Create(Guid.NewGuid(), scope, "feedback.v1", "evt-003", "rcpt_alpha", UsageCategory.Rejected, "sha256:r1", BaseTime.AddMinutes(2)),
            BaseTime.AddMinutes(2));
        var r2Suppressed = await store.RecordAsync(
            UsageFact.Create(Guid.NewGuid(), scope, "suppression.v1", "evt-004", "rcpt_beta", UsageCategory.Suppressed, "sha256:s1", BaseTime.AddMinutes(3)),
            BaseTime.AddMinutes(3));

        Assert.True(r1Accepted1.IsRecorded);
        Assert.True(r1Accepted2.IsRecorded);
        Assert.True(r1Rejected.IsRecorded);
        Assert.True(r2Suppressed.IsRecorded);

        var summary = await store.GetSummaryAsync(scope);
        Assert.Equal(2, summary.AcceptedEvents);
        Assert.Equal(1, summary.RejectedEvents);
        Assert.Equal(1, summary.SuppressedEvents);
        Assert.Equal(4, summary.TotalEvents);
        Assert.Equal(1, summary.DistinctAcceptedRecipients);
        Assert.Equal(1, summary.DistinctRejectedRecipients);
        Assert.Equal(1, summary.DistinctSuppressedRecipients);
        Assert.Equal(2, summary.DistinctRecipients);
        Assert.Equal(4, await CountAsync("mailer_usage_facts"));
    }

    [Fact]
    public async Task Identical_Replay_Is_Deduplicated_And_Concurrent_Replay_Meters_Once()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        var originalId = Guid.NewGuid();

        await using (var context = _fixture.CreateContext())
        {
            var store = new UsageStore(context);
            var first = await store.RecordAsync(
                UsageFact.Create(originalId, scope, "intake.v1", "evt-seq-1", "rcpt_seq", UsageCategory.Accepted, "sha256:same", BaseTime),
                BaseTime);
            var replay = await store.RecordAsync(
                UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-seq-1", "rcpt_seq", UsageCategory.Accepted, "sha256:same", BaseTime),
                BaseTime.AddSeconds(5));

            Assert.True(first.IsRecorded);
            Assert.Equal(originalId, first.FactId);
            Assert.True(replay.IsDuplicate);
            Assert.Equal(originalId, replay.FactId);
        }

        const int concurrentCalls = 12;
        var results = await Task.WhenAll(Enumerable.Range(0, concurrentCalls).Select(async index =>
        {
            await using var context = _fixture.CreateContext();
            var store = new UsageStore(context);
            return await store.RecordAsync(
                UsageFact.Create(
                    Guid.NewGuid(),
                    scope,
                    "intake.v1",
                    "evt-race-1",
                    "rcpt_race",
                    UsageCategory.Accepted,
                    "sha256:race",
                    BaseTime),
                BaseTime.AddMilliseconds(index));
        }));

        Assert.Equal(1, results.Count(result => result.IsRecorded));
        Assert.Equal(concurrentCalls - 1, results.Count(result => result.IsDuplicate));
        Assert.Equal(0, results.Count(result => result.IsConflict));

        var winnerId = results.Single(result => result.IsRecorded).FactId;
        Assert.All(results, result => Assert.Equal(winnerId, result.FactId));

        await using var summaryContext = _fixture.CreateContext();
        var summary = await new UsageStore(summaryContext).GetSummaryAsync(scope);
        Assert.Equal(2, summary.AcceptedEvents);
        Assert.Equal(2, summary.DistinctRecipients);
        Assert.Equal(2, await CountAsync("mailer_usage_facts"));
    }

    [Fact]
    public async Task Changed_Category_Or_Payload_Returns_Typed_Conflict_Without_Overwrite_Or_Second_Meter()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        var originalId = Guid.NewGuid();
        await using var context = _fixture.CreateContext();
        var store = new UsageStore(context);

        var recorded = await store.RecordAsync(
            UsageFact.Create(originalId, scope, "intake.v1", "evt-conflict-1", "rcpt_c1", UsageCategory.Accepted, "sha256:orig", BaseTime),
            BaseTime);
        Assert.True(recorded.IsRecorded);

        var changedCategory = await store.RecordAsync(
            UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-conflict-1", "rcpt_c1", UsageCategory.Rejected, "sha256:orig", BaseTime),
            BaseTime.AddSeconds(1));
        Assert.True(changedCategory.IsConflict);
        Assert.Equal(originalId, changedCategory.FactId);
        Assert.Equal(UsageCategory.Accepted, changedCategory.StoredCategory);
        Assert.Equal("sha256:orig", changedCategory.StoredPayloadDigest);

        var changedPayload = await store.RecordAsync(
            UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-conflict-1", "rcpt_c1", UsageCategory.Accepted, "sha256:mutated", BaseTime),
            BaseTime.AddSeconds(2));
        Assert.True(changedPayload.IsConflict);
        Assert.Equal(originalId, changedPayload.FactId);
        Assert.Equal(UsageCategory.Accepted, changedPayload.StoredCategory);
        Assert.Equal("sha256:orig", changedPayload.StoredPayloadDigest);

        var summary = await store.GetSummaryAsync(scope);
        Assert.Equal(1, summary.AcceptedEvents);
        Assert.Equal(0, summary.RejectedEvents);
        Assert.Equal(1, summary.TotalEvents);
        Assert.Equal(1, await CountAsync("mailer_usage_facts"));
    }

    [Fact]
    public async Task Concurrent_Conflicting_Category_Race_Meters_Once_And_Returns_Conflict()
    {
        var scope = CreateScope("acme", "billing", "transactional");

        var acceptedTask = Task.Run(async () =>
        {
            await using var context = _fixture.CreateContext();
            return await new UsageStore(context).RecordAsync(
                UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-race-conflict", "rcpt_rc", UsageCategory.Accepted, "sha256:p1", BaseTime),
                BaseTime);
        });

        var rejectedTask = Task.Run(async () =>
        {
            await using var context = _fixture.CreateContext();
            return await new UsageStore(context).RecordAsync(
                UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-race-conflict", "rcpt_rc", UsageCategory.Rejected, "sha256:p2", BaseTime),
                BaseTime);
        });

        var results = await Task.WhenAll(acceptedTask, rejectedTask);
        Assert.Equal(1, results.Count(result => result.IsRecorded));
        Assert.Equal(1, results.Count(result => result.IsConflict));
        Assert.Equal(1, await CountAsync("mailer_usage_facts"));
    }

    [Fact]
    public async Task Foreign_Tenant_App_And_Stream_Scopes_Are_Isolated()
    {
        var acmeTransactional = CreateScope("acme", "billing", "transactional");
        var globexTransactional = CreateScope("globex", "billing", "transactional");
        var globexReports = CreateScope("globex", "billing", "reports");

        await using var context = _fixture.CreateContext();
        var store = new UsageStore(context);

        var r1 = await store.RecordAsync(
            UsageFact.Create(Guid.NewGuid(), acmeTransactional, "intake.v1", "evt-shared", "rcpt_shared", UsageCategory.Accepted, "sha256:1", BaseTime),
            BaseTime);
        var r2 = await store.RecordAsync(
            UsageFact.Create(Guid.NewGuid(), globexTransactional, "intake.v1", "evt-shared", "rcpt_shared", UsageCategory.Rejected, "sha256:2", BaseTime),
            BaseTime);
        var r3 = await store.RecordAsync(
            UsageFact.Create(Guid.NewGuid(), globexReports, "intake.v1", "evt-shared", "rcpt_shared", UsageCategory.Suppressed, "sha256:3", BaseTime),
            BaseTime);

        Assert.True(r1.IsRecorded);
        Assert.True(r2.IsRecorded);
        Assert.True(r3.IsRecorded);

        var s1 = await store.GetSummaryAsync(acmeTransactional);
        Assert.Equal(1, s1.AcceptedEvents);
        Assert.Equal(0, s1.RejectedEvents);
        Assert.Equal(0, s1.SuppressedEvents);

        var s2 = await store.GetSummaryAsync(globexTransactional);
        Assert.Equal(0, s2.AcceptedEvents);
        Assert.Equal(1, s2.RejectedEvents);
        Assert.Equal(0, s2.SuppressedEvents);

        var s3 = await store.GetSummaryAsync(globexReports);
        Assert.Equal(0, s3.AcceptedEvents);
        Assert.Equal(0, s3.RejectedEvents);
        Assert.Equal(1, s3.SuppressedEvents);
    }

    [Fact]
    public async Task Same_Tenant_And_Stream_With_Different_Applications_Are_Isolated()
    {
        await _fixture.ExecuteAsync("""
            INSERT INTO mailer_applications (tenant_id, app_id, created_at)
            VALUES ('acme', 'marketing', now()), ('acme', 'alerts', now())
            ON CONFLICT DO NOTHING;
            INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at)
            VALUES ('acme', 'marketing', 'transactional', now()), ('acme', 'alerts', 'transactional', now())
            ON CONFLICT DO NOTHING;
            """);

        var billingScope = CreateScope("acme", "billing", "transactional");
        var marketingScope = CreateScope("acme", "marketing", "transactional");
        var alertsScope = CreateScope("acme", "alerts", "transactional");

        await using var context = _fixture.CreateContext();
        var store = new UsageStore(context);

        var billingWrite = await store.RecordAsync(
            UsageFact.Create(Guid.NewGuid(), billingScope, "intake.v1", "evt-app-shared", "rcpt_app", UsageCategory.Accepted, "sha256:app1", BaseTime),
            BaseTime);
        var marketingWrite = await store.RecordAsync(
            UsageFact.Create(Guid.NewGuid(), marketingScope, "intake.v1", "evt-app-shared", "rcpt_app", UsageCategory.Rejected, "sha256:app2", BaseTime),
            BaseTime);

        Assert.True(billingWrite.IsRecorded);
        Assert.True(marketingWrite.IsRecorded);

        var billingSummary = await store.GetSummaryAsync(billingScope);
        Assert.Equal(1, billingSummary.AcceptedEvents);
        Assert.Equal(0, billingSummary.RejectedEvents);
        Assert.Equal(0, billingSummary.SuppressedEvents);
        Assert.Equal(1, billingSummary.TotalEvents);
        Assert.Equal(1, billingSummary.DistinctRecipients);

        var marketingSummary = await store.GetSummaryAsync(marketingScope);
        Assert.Equal(0, marketingSummary.AcceptedEvents);
        Assert.Equal(1, marketingSummary.RejectedEvents);
        Assert.Equal(0, marketingSummary.SuppressedEvents);
        Assert.Equal(1, marketingSummary.TotalEvents);
        Assert.Equal(1, marketingSummary.DistinctRecipients);

        // A wrong-app query under the same tenant and stream must expose zero facts.
        var alertsSummary = await store.GetSummaryAsync(alertsScope);
        Assert.Equal(0, alertsSummary.AcceptedEvents);
        Assert.Equal(0, alertsSummary.RejectedEvents);
        Assert.Equal(0, alertsSummary.SuppressedEvents);
        Assert.Equal(0, alertsSummary.TotalEvents);
        Assert.Equal(0, alertsSummary.DistinctRecipients);

        Assert.Equal(2, await CountAsync("mailer_usage_facts"));
    }

    [Fact]
    public async Task Bounded_Time_Window_Filters_Summary_Correctly()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        await using var context = _fixture.CreateContext();
        var store = new UsageStore(context);

        await store.RecordAsync(
            UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-t1", "rcpt_1", UsageCategory.Accepted, "sha256:1", BaseTime),
            BaseTime);
        await store.RecordAsync(
            UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-t2", "rcpt_2", UsageCategory.Rejected, "sha256:2", BaseTime.AddHours(1)),
            BaseTime.AddHours(1));
        await store.RecordAsync(
            UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-t3", "rcpt_3", UsageCategory.Suppressed, "sha256:3", BaseTime.AddHours(2)),
            BaseTime.AddHours(2));

        var window = await store.GetSummaryAsync(scope, BaseTime, BaseTime.AddHours(2));
        Assert.Equal(1, window.AcceptedEvents);
        Assert.Equal(1, window.RejectedEvents);
        Assert.Equal(0, window.SuppressedEvents);
        Assert.Equal(2, window.TotalEvents);
        Assert.Equal(2, window.DistinctRecipients);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.GetSummaryAsync(scope, BaseTime.AddHours(2), BaseTime));
    }

    [Fact]
    public async Task Malformed_Default_And_Unknown_Facts_Are_Rejected_Before_Any_Write()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        await using var context = _fixture.CreateContext();
        var store = new UsageStore(context);

        Assert.Throws<ArgumentException>(() =>
            UsageFact.Create(Guid.Empty, scope, "intake.v1", "evt-1", "rcpt_1", UsageCategory.Accepted, "sha256:1", BaseTime));
        Assert.Throws<ArgumentException>(() =>
            UsageFact.Create(Guid.NewGuid(), default, "intake.v1", "evt-1", "rcpt_1", UsageCategory.Accepted, "sha256:1", BaseTime));
        Assert.Throws<ArgumentException>(() =>
            UsageFact.Create(Guid.NewGuid(), scope, "", "evt-1", "rcpt_1", UsageCategory.Accepted, "sha256:1", BaseTime));
        Assert.Throws<ArgumentException>(() =>
            UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt 1", "rcpt_1", UsageCategory.Accepted, "sha256:1", BaseTime));
        Assert.Throws<ArgumentException>(() =>
            UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-1", "user@example.invalid", UsageCategory.Accepted, "sha256:1", BaseTime));
        Assert.Throws<ArgumentException>(() =>
            UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-1", "rcpt_1", (UsageCategory)99, "sha256:1", BaseTime));
        Assert.Throws<ArgumentException>(() =>
            UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-1", "rcpt_1", UsageCategory.Accepted, "", BaseTime));
        Assert.Throws<ArgumentException>(() =>
            UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-1", "rcpt_1", UsageCategory.Accepted, "sha256:1", default));

        await Assert.ThrowsAsync<ArgumentNullException>(() => store.RecordAsync(null!, BaseTime));

        var valid = UsageFact.Create(Guid.NewGuid(), scope, "intake.v1", "evt-1", "rcpt_1", UsageCategory.Accepted, "sha256:1", BaseTime);
        await Assert.ThrowsAsync<ArgumentException>(() => store.RecordAsync(valid, default));
        await Assert.ThrowsAsync<ArgumentException>(() => store.GetSummaryAsync(default));

        Assert.Equal(0, await CountAsync("mailer_usage_facts"));
    }

    [Fact]
    public async Task Rollback_On_Injected_Failure_Leaves_No_Phantom_Rows()
    {
        var scope = CreateScope("acme", "billing", "transactional");

        await _fixture.ExecuteAsync("""
            CREATE OR REPLACE FUNCTION mailer_test_fail_usage() RETURNS trigger
            LANGUAGE plpgsql AS $$
            BEGIN
              RAISE EXCEPTION 'injected usage failure' USING ERRCODE = 'P0001';
            END;
            $$;
            CREATE TRIGGER mailer_test_fail_usage_trg BEFORE INSERT ON mailer_usage_facts
            FOR EACH ROW EXECUTE FUNCTION mailer_test_fail_usage();
            """);

        try
        {
            await using var context = _fixture.CreateContext();
            var store = new UsageStore(context);
            var fact = UsageFact.Create(
                Guid.NewGuid(),
                scope,
                "intake.v1",
                "evt-rollback",
                "rcpt_rb",
                UsageCategory.Accepted,
                "sha256:rb",
                BaseTime);

            await Assert.ThrowsAsync<PostgresException>(() => store.RecordAsync(fact, BaseTime));

            Assert.Equal(0, await CountAsync("mailer_usage_facts"));
            var summary = await store.GetSummaryAsync(scope);
            Assert.Equal(0, summary.TotalEvents);
            Assert.Equal(0, summary.DistinctRecipients);
        }
        finally
        {
            await _fixture.ExecuteAsync("""
                DROP TRIGGER IF EXISTS mailer_test_fail_usage_trg ON mailer_usage_facts;
                DROP FUNCTION IF EXISTS mailer_test_fail_usage();
                """);
        }
    }

    private static Scope CreateScope(string tenant, string app, string stream) =>
        Scope.Create(TenantId.Create(tenant), AppId.Create(app), StreamId.Create(stream));

    private async Task<bool> TableExistsAsync(string table)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT to_regclass(@name) IS NOT NULL", connection);
        command.Parameters.AddWithValue("name", table);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private async Task<int> CountAsync(string table)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT COUNT(*) FROM {table}", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }
}
