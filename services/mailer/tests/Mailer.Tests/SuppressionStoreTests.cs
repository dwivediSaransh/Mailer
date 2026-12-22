using System;
using System.Linq;
using System.Threading.Tasks;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the durable suppression ledger (migration 008): a confirmed invalid
/// recipient or complaint blocks the exact scope it was recorded for and no other app, stream or
/// tenant; a tenant-level block covers the streams inside it; a global abuse block covers every
/// tenant; a replayed source event is a duplicate and writes no second row; and a transient
/// delivery failure is not a suppression at all (the domain has no transient reason and cannot
/// be parsed from text). Runs on the pre-provisioned shared PostgreSQL test container; no live
/// mail and no transport.
/// </summary>
public sealed class SuppressionStoreTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    private const string Recipient = "buyer@example.invalid";

    private readonly IntakeMigrationFixture _fixture;

    public SuppressionStoreTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        if (!await TableExistsAsync("mailer_suppressions"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("008_suppression.sql"));
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Stream_Scoped_InvalidRecipient_Blocks_Only_That_Stream()
    {
        var scope = Scope.Create(Tenant("acme"), App("billing"), Stream("transactional"));
        var otherApp = Scope.Create(Tenant("acme"), App("billing"), Stream("reports"));
        var otherTenant = Scope.Create(Tenant("globex"), App("billing"), Stream("transactional"));

        var store = new SuppressionStore(_fixture.CreateContext());
        var write = await store.RecordAsync(SuppressionRecord.Create(
            scope, Recipient, SuppressionReason.InvalidRecipient, "feedback.local", "evt-0001", Now));

        Assert.Equal(SuppressionWriteStatus.Recorded, write.Status);
        Assert.NotEqual(Guid.Empty, write.Id);

        var decision = await store.IsSuppressedAsync(scope, Recipient);
        Assert.True(decision.IsSuppressed);
        Assert.Single(decision.Matches);
        Assert.Equal(SuppressionReason.InvalidRecipient, decision.Matches[0].Reason);
        Assert.Equal(SuppressionScopeKind.Stream, decision.Matches[0].ScopeKind);

        Assert.False((await store.IsSuppressedAsync(otherApp, Recipient)).IsSuppressed);
        Assert.False((await store.IsSuppressedAsync(otherTenant, Recipient)).IsSuppressed);
        Assert.Equal(1, await CountAsync("mailer_suppressions"));
    }

    [Fact]
    public async Task Tenant_Scoped_Complaint_Covers_Streams_Inside_Tenant_Only()
    {
        var store = new SuppressionStore(_fixture.CreateContext());

        var tenantBlock = await store.RecordAsync(SuppressionRecord.CreateTenant(
            Tenant("acme"), Recipient, SuppressionReason.Complaint, "feedback.local", "cmp-0002", Now));
        Assert.Equal(SuppressionWriteStatus.Recorded, tenantBlock.Status);

        Assert.True((await store.IsSuppressedAsync(
            Scope.Create(Tenant("acme"), App("billing"), Stream("transactional")), Recipient)).IsSuppressed);
        Assert.True((await store.IsSuppressedAsync(
            Scope.Create(Tenant("acme"), App("billing"), Stream("reports")), Recipient)).IsSuppressed);
        Assert.True((await store.IsSuppressedAsync(
            Scope.Create(Tenant("acme"), App("reports"), Stream("transactional")), Recipient)).IsSuppressed);
        Assert.False((await store.IsSuppressedAsync(
            Scope.Create(Tenant("globex"), App("billing"), Stream("transactional")), Recipient)).IsSuppressed);
        Assert.False((await store.IsSuppressedAsync(
            Scope.Create(Tenant("globex"), App("billing"), Stream("transactional")), "other@example.invalid")).IsSuppressed);

        Assert.Equal(1, await CountAsync("mailer_suppressions"));
        Assert.Equal(1, await CountAsync("mailer_suppressions", "WHERE scope_kind = 'tenant'"));
        Assert.Equal(0, await CountAsync("mailer_suppressions", "WHERE scope_kind = 'global'"));
    }

    [Fact]
    public async Task App_Scoped_Block_Covers_Streams_Inside_App_Only()
    {
        var store = new SuppressionStore(_fixture.CreateContext());

        var appBlock = await store.RecordAsync(SuppressionRecord.CreateApp(
            Tenant("acme"), App("billing"), Recipient, SuppressionReason.InvalidRecipient,
            "feedback.local", "app-0001", Now));
        Assert.Equal(SuppressionWriteStatus.Recorded, appBlock.Status);

        Assert.True((await store.IsSuppressedAsync(
            Scope.Create(Tenant("acme"), App("billing"), Stream("transactional")), Recipient)).IsSuppressed);
        Assert.True((await store.IsSuppressedAsync(
            Scope.Create(Tenant("acme"), App("billing"), Stream("reports")), Recipient)).IsSuppressed);
        Assert.False((await store.IsSuppressedAsync(
            Scope.Create(Tenant("acme"), App("reports"), Stream("transactional")), Recipient)).IsSuppressed);
        Assert.False((await store.IsSuppressedAsync(
            Scope.Create(Tenant("globex"), App("billing"), Stream("transactional")), Recipient)).IsSuppressed);

        Assert.Equal(1, await CountAsync("mailer_suppressions"));
        Assert.Equal(1, await CountAsync("mailer_suppressions", "WHERE scope_kind = 'app'"));
    }

    [Fact]
    public async Task Global_Block_Covers_Every_Tenant_And_Scoped_Block_Does_Not_Leave_Its_Tenant()
    {
        var store = new SuppressionStore(_fixture.CreateContext());

        var scoped = await store.RecordAsync(SuppressionRecord.Create(
            Scope.Create(Tenant("acme"), App("billing"), Stream("transactional")),
            Recipient,
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "evt-0003",
            Now));

        var global = await store.RecordAsync(SuppressionRecord.CreateGlobal(
            "abuse@example.invalid", SuppressionReason.Complaint, Now));

        Assert.Equal(SuppressionWriteStatus.Recorded, scoped.Status);
        Assert.Equal(SuppressionWriteStatus.Recorded, global.Status);

        Assert.True((await store.IsSuppressedAsync(
            Scope.Create(Tenant("acme"), App("billing"), Stream("transactional")), Recipient)).IsSuppressed);
        Assert.False((await store.IsSuppressedAsync(
            Scope.Create(Tenant("globex"), App("billing"), Stream("transactional")), Recipient)).IsSuppressed);
        Assert.True((await store.IsSuppressedAsync(
            Scope.Create(Tenant("globex"), App("reports"), Stream("transactional")), "abuse@example.invalid")).IsSuppressed);
        Assert.True((await store.IsSuppressedAsync(
            Scope.Create(Tenant("globex"), App("billing"), Stream("transactional")), "abuse@example.invalid")).IsSuppressed);

        Assert.Equal(2, await CountAsync("mailer_suppressions"));
        Assert.Equal(1, await CountAsync("mailer_suppressions", "WHERE scope_kind = 'global'"));
    }

    [Fact]
    public async Task Transient_Failure_Is_Not_A_Suppression_And_Cannot_Be_Parsed()
    {
        Assert.Equal(2, Enum.GetValues<SuppressionReason>().Length);

        foreach (var transientText in new[] { "transient", "mailbox_full", "temporary_failure", "retryable" })
        {
            Assert.False(SuppressionRecord.TryParseReason(transientText, out var reason));
            Assert.Equal(default, reason);
        }

        Assert.True(SuppressionRecord.TryParseReason("complaint", out var complaint));
        Assert.Equal(SuppressionReason.Complaint, complaint);
        Assert.True(SuppressionRecord.TryParseReason("invalid_recipient", out var invalid));
        Assert.Equal(SuppressionReason.InvalidRecipient, invalid);

        var store = new SuppressionStore(_fixture.CreateContext());
        var scope = Scope.Create(Tenant("acme"), App("billing"), Stream("transactional"));

        // A transient outcome never produces a ledger row, so the recipient stays deliverable.
        Assert.False((await store.IsSuppressedAsync(scope, Recipient)).IsSuppressed);
        Assert.Equal(0, await CountAsync("mailer_suppressions"));
    }

    [Fact]
    public async Task Replayed_Source_Event_Is_Duplicate_And_Does_Not_Add_A_Row()
    {
        var store = new SuppressionStore(_fixture.CreateContext());
        var scope = Scope.Create(Tenant("acme"), App("billing"), Stream("transactional"));
        var first = SuppressionRecord.Create(scope, Recipient, SuppressionReason.Complaint, "feedback.local", "evt-dupe", Now);

        var written = await store.RecordAsync(first);
        var replay = await store.RecordAsync(first);

        Assert.Equal(SuppressionWriteStatus.Recorded, written.Status);
        Assert.Equal(SuppressionWriteStatus.Duplicate, replay.Status);
        Assert.Equal(Guid.Empty, replay.Id);
        Assert.Equal(1, await CountAsync("mailer_suppressions"));

        var decision = await store.IsSuppressedAsync(scope, Recipient);
        Assert.True(decision.IsSuppressed);
        Assert.Single(decision.Matches);
    }

    [Fact]
    public async Task Distinct_Source_Events_For_The_Same_Recipient_Are_Kept_Separately()
    {
        var store = new SuppressionStore(_fixture.CreateContext());
        var scope = Scope.Create(Tenant("acme"), App("billing"), Stream("transactional"));

        await store.RecordAsync(SuppressionRecord.Create(scope, Recipient, SuppressionReason.Complaint, "feedback.local", "evt-a", Now));
        await store.RecordAsync(SuppressionRecord.Create(scope, Recipient, SuppressionReason.InvalidRecipient, "feedback.local", "evt-b", Now.AddMinutes(1)));

        var decision = await store.IsSuppressedAsync(scope, Recipient);
        Assert.True(decision.IsSuppressed);
        Assert.Equal(2, decision.Matches.Count);
        Assert.Equal(2, await CountAsync("mailer_suppressions"));
        Assert.Contains(decision.Matches, match => match.Reason == SuppressionReason.Complaint);
        Assert.Contains(decision.Matches, match => match.Reason == SuppressionReason.InvalidRecipient);
    }

    private static TenantId Tenant(string value) => TenantId.Create(value);
    private static AppId App(string value) => AppId.Create(value);
    private static StreamId Stream(string value) => StreamId.Create(value);

    private async Task<bool> TableExistsAsync(string table)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT to_regclass(@name) IS NOT NULL",
            connection);
        command.Parameters.AddWithValue("name", table);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private async Task<int> CountAsync(string table, string where = "")
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT COUNT(*) FROM {table}{(string.IsNullOrEmpty(where) ? string.Empty : " " + where)}",
            connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }
}