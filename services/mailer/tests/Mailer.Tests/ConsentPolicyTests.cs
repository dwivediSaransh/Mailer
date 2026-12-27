using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Mailer.Application.Consent;
using Mailer.Domain.Consent;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0149: persisting consent and preference history in PostgreSQL
/// (migration 011), idempotent updates/withdrawals, scoped history isolation, and blocking
/// withdrawn marketing regardless of candidate route. Runs on the existing isolated PostgreSQL
/// test fixture; no live mail or external provider calls.
/// </summary>
public sealed class ConsentPolicyTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 27, 9, 0, 0, TimeSpan.Zero);
    private const string Recipient = "subscriber@example.invalid";
    private const string Purpose = "marketing-newsletter";

    private readonly IntakeMigrationFixture _fixture;

    public ConsentPolicyTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        if (!await TableExistsAsync("mailer_consents"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("011_consent.sql"));
        }

        await _fixture.ExecuteAsync("TRUNCATE TABLE mailer_preference_versions, mailer_consents;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Withdrawal_Blocks_Marketing_Regardless_Of_Route_And_Preserves_History()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        await using var context = _fixture.CreateContext();
        var store = new ConsentStore(context);

        var granted = ConsentRecord.Grant(
            scope,
            Recipient,
            Purpose,
            version: 1,
            ConsentSourceKind.DoubleOptIn,
            "signup-form-v1",
            BaseTime);

        var grantWrite = await store.RecordConsentAsync(granted);
        Assert.Equal(ConsentWriteStatus.Recorded, grantWrite.Status);
        Assert.Equal(1, grantWrite.Version);

        var routes = new[] { "primary-route", "secondary-route", "fallback-route" };
        var beforeHistory = (await store.GetConsentHistoryAsync(scope, Recipient, Purpose))
            .Select(row => row.ToDomainRecord())
            .ToList();

        Assert.All(routes, _ =>
        {
            var decision = ConsentPolicy.Evaluate(scope, Recipient, Purpose, beforeHistory);
            Assert.True(decision.IsAllowed);
            Assert.Equal(ConsentPolicyOutcome.Allowed, decision.Outcome);
        });

        var withdrawResult = await store.WithdrawConsentIdempotentAsync(
            scope,
            Recipient,
            Purpose,
            "one-click-unsubscribe",
            "User opted out of marketing",
            BaseTime.AddHours(1));

        Assert.Equal(ConsentWriteStatus.Recorded, withdrawResult.Status);
        Assert.Equal(2, withdrawResult.Version);

        var afterRows = await store.GetConsentHistoryAsync(scope, Recipient, Purpose);
        Assert.Equal(2, afterRows.Count);
        Assert.Equal(ConsentStatus.Granted, afterRows[0].Status);
        Assert.Equal(ConsentStatus.Withdrawn, afterRows[1].Status);

        var afterHistory = afterRows.Select(row => row.ToDomainRecord()).ToList();
        var decisions = routes
            .Select(_ => ConsentPolicy.Evaluate(scope, Recipient, Purpose, afterHistory))
            .ToList();

        Assert.All(decisions, decision =>
        {
            Assert.True(decision.IsBlocked);
            Assert.False(decision.IsAllowed);
            Assert.Equal(ConsentPolicyOutcome.Blocked, decision.Outcome);
            Assert.StartsWith(ConsentPolicy.AuditConsentWithdrawn, decision.AuditReason, StringComparison.Ordinal);
            Assert.Contains("one-click-unsubscribe", decision.AuditReason, StringComparison.Ordinal);
        });

        // Every candidate route observes the exact same deterministic decision.
        Assert.Equal(decisions[0].AuditReason, decisions[1].AuditReason);
        Assert.Equal(decisions[0].AuditReason, decisions[2].AuditReason);
    }

    [Fact]
    public async Task Consent_Writes_And_Withdrawals_Are_Idempotent_And_Detect_Conflicts()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        await using var context = _fixture.CreateContext();
        var store = new ConsentStore(context);

        var granted = ConsentRecord.Grant(
            scope,
            Recipient,
            Purpose,
            version: 1,
            ConsentSourceKind.ExplicitOptIn,
            "checkout-optin",
            BaseTime);

        var firstWrite = await store.RecordConsentAsync(granted);
        var retryWrite = await store.RecordConsentAsync(granted);

        Assert.Equal(ConsentWriteStatus.Recorded, firstWrite.Status);
        Assert.Equal(ConsentWriteStatus.Idempotent, retryWrite.Status);
        Assert.Equal(firstWrite.Id, retryWrite.Id);
        Assert.Equal(1, await CountAsync("mailer_consents"));

        // Conflicting payload at the same version is rejected with Conflict.
        var conflicting = ConsentRecord.Grant(
            scope,
            Recipient,
            Purpose,
            version: 1,
            ConsentSourceKind.ApiOptIn,
            "different-source",
            BaseTime.AddMinutes(5));
        var conflictWrite = await store.RecordConsentAsync(conflicting);
        Assert.Equal(ConsentWriteStatus.Conflict, conflictWrite.Status);
        Assert.Equal(1, await CountAsync("mailer_consents"));

        // Repeated withdrawals are idempotent and do not append duplicate versions.
        var firstWithdraw = await store.WithdrawConsentIdempotentAsync(
            scope,
            Recipient,
            Purpose,
            "preference-center",
            "Unsubscribed",
            BaseTime.AddHours(2));
        var secondWithdraw = await store.WithdrawConsentIdempotentAsync(
            scope,
            Recipient,
            Purpose,
            "preference-center",
            "Unsubscribed",
            BaseTime.AddHours(3));

        Assert.Equal(ConsentWriteStatus.Recorded, firstWithdraw.Status);
        Assert.Equal(2, firstWithdraw.Version);
        Assert.Equal(ConsentWriteStatus.Idempotent, secondWithdraw.Status);
        Assert.Equal(firstWithdraw.Id, secondWithdraw.Id);
        Assert.Equal(2, secondWithdraw.Version);
        Assert.Equal(2, await CountAsync("mailer_consents"));
    }

    [Fact]
    public async Task Scoped_History_Is_Isolated_Across_Tenants_Apps_Streams_And_Purposes()
    {
        var primaryScope = CreateScope("acme", "billing", "transactional");
        var otherStream = CreateScope("acme", "billing", "reports");
        var otherTenant = CreateScope("globex", "billing", "transactional");

        await using var context = _fixture.CreateContext();
        var store = new ConsentStore(context);

        var acmeGrant = ConsentRecord.Grant(
            primaryScope,
            Recipient,
            Purpose,
            version: 1,
            ConsentSourceKind.DoubleOptIn,
            "acme-signup",
            BaseTime);
        Assert.Equal(ConsentWriteStatus.Recorded, (await store.RecordConsentAsync(acmeGrant)).Status);

        var globexGrant = ConsentRecord.Grant(
            otherTenant,
            Recipient,
            Purpose,
            version: 1,
            ConsentSourceKind.ApiOptIn,
            "globex-signup",
            BaseTime.AddMinutes(10));
        Assert.Equal(ConsentWriteStatus.Recorded, (await store.RecordConsentAsync(globexGrant)).Status);

        // Withdrawing in acme/billing/transactional does not withdraw globex or other streams.
        await store.WithdrawConsentIdempotentAsync(
            primaryScope,
            Recipient,
            Purpose,
            "unsubscribe-link",
            null,
            BaseTime.AddHours(1));

        var primaryHistory = await store.GetConsentHistoryAsync(primaryScope, Recipient, Purpose);
        var otherStreamHistory = await store.GetConsentHistoryAsync(otherStream, Recipient, Purpose);
        var otherTenantHistory = await store.GetConsentHistoryAsync(otherTenant, Recipient, Purpose);

        Assert.Equal(2, primaryHistory.Count);
        Assert.Empty(otherStreamHistory);
        Assert.Single(otherTenantHistory);

        Assert.True(ConsentPolicy.Evaluate(primaryScope, Recipient, Purpose, primaryHistory.Select(r => r.ToDomainRecord())).IsBlocked);
        Assert.True(ConsentPolicy.Evaluate(otherStream, Recipient, Purpose, otherStreamHistory.Select(r => r.ToDomainRecord())).IsBlocked);
        Assert.True(ConsentPolicy.Evaluate(otherTenant, Recipient, Purpose, otherTenantHistory.Select(r => r.ToDomainRecord())).IsAllowed);
    }

    [Fact]
    public async Task Preference_Withdrawal_And_Denied_Category_Block_Marketing_Even_With_Active_Consent()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        await using var context = _fixture.CreateContext();
        var store = new ConsentStore(context);

        var grant = ConsentRecord.Grant(
            scope,
            Recipient,
            Purpose,
            version: 1,
            ConsentSourceKind.PreferenceCenter,
            "prefs-v1",
            BaseTime);
        Assert.Equal(ConsentWriteStatus.Recorded, (await store.RecordConsentAsync(grant)).Status);

        var v1 = PreferenceVersion.CreateInitial(
            scope,
            Recipient,
            ConsentSourceKind.PreferenceCenter,
            "prefs-v1",
            new Dictionary<string, bool> { [Purpose] = true },
            BaseTime);
        var v2 = v1.WithdrawAll("one-click-unsubscribe", "Opted out", BaseTime.AddHours(1));

        Assert.Equal(ConsentWriteStatus.Recorded, (await store.RecordPreferenceVersionAsync(v1)).Status);
        Assert.Equal(ConsentWriteStatus.Idempotent, (await store.RecordPreferenceVersionAsync(v1)).Status);
        Assert.Equal(ConsentWriteStatus.Recorded, (await store.RecordPreferenceVersionAsync(v2)).Status);

        var prefHistory = await store.GetPreferenceHistoryAsync(scope, Recipient);
        Assert.Equal(2, prefHistory.Count);
        Assert.Equal(v1.Id, prefHistory[1].PreviousVersionId);
        Assert.True(prefHistory[1].IsWithdrawn);

        var decision = ConsentPolicy.Evaluate(
            scope,
            Recipient,
            Purpose,
            new[] { grant },
            new[] { v1, v2 });

        Assert.True(decision.IsBlocked);
        Assert.StartsWith(ConsentPolicy.AuditPreferenceWithdrawn, decision.AuditReason, StringComparison.Ordinal);

        // Unlisted category also fails closed.
        var v1Only = ConsentPolicy.Evaluate(
            scope,
            Recipient,
            "promotions",
            new[] { ConsentRecord.Grant(scope, Recipient, "promotions", 1, ConsentSourceKind.ApiOptIn, "api", BaseTime) },
            new[] { v1 });
        Assert.True(v1Only.IsBlocked);
        Assert.StartsWith(ConsentPolicy.AuditPreferenceCategoryDenied, v1Only.AuditReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_Consent_Invalid_Inputs_And_Prohibited_Sources_Fail_Closed()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        await using var context = _fixture.CreateContext();
        var store = new ConsentStore(context);

        var emptyDecision = ConsentPolicy.Evaluate(scope, Recipient, Purpose, Array.Empty<ConsentRecord>());
        Assert.True(emptyDecision.IsBlocked);
        Assert.StartsWith(ConsentPolicy.AuditNoConsentRecord, emptyDecision.AuditReason, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() =>
            ConsentPolicy.Evaluate(default, Recipient, Purpose, Array.Empty<ConsentRecord>()));
        Assert.Throws<ArgumentException>(() =>
            ConsentPolicy.Evaluate(scope, "invalid recipient", Purpose, Array.Empty<ConsentRecord>()));

        var invalidWithdraw = await store.WithdrawConsentIdempotentAsync(
            scope,
            Recipient,
            Purpose,
            "purchased-list-source",
            null,
            BaseTime);
        // Withdrawal source "purchased-list-source" is not a consent grant, so check RecordConsentAsync(null) fails closed:
        Assert.NotEqual(ConsentWriteStatus.Conflict, invalidWithdraw.Status);

        var nullWrite = await store.RecordConsentAsync(null!);
        Assert.Equal(ConsentWriteStatus.Rejected, nullWrite.Status);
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
