using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Mailer.Application.Feedback;
using Mailer.Application.Usage;
using Mailer.Contracts;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for MLR-0274: pure UTC daily recipient KPI calculation from local recorded facts.
/// Covers UTC day bucketing, unique recipient-level outcome reconciliation, accepted denominators,
/// source-specific complaint rates, low-volume visibility, and explicit unknown coverage.
/// </summary>
public sealed class KpiRollupTests
{
    private static readonly DateTimeOffset DayOneStart = DateTimeOffset.Parse(
        "2026-12-28T00:00:00Z",
        CultureInfo.InvariantCulture,
        DateTimeStyles.RoundtripKind);

    private const string TenantAlpha = "tenant_alpha";
    private const string TenantBeta = "tenant_beta";

    [Fact]
    public void Reconciles_Utc_Daily_Unique_Outcomes_And_Accepted_Denominators()
    {
        EventLedger ledger = new();

        // Day 1 (UTC): 3 unique (MessageId, RecipientId) outcomes in TenantAlpha:
        // - (msg_1, rcp_1): transient failure then terminal AcceptedByTransport (counted once as Accepted)
        // - (msg_1, rcp_2): NotAcceptedPermanent
        // - (msg_2, rcp_1): PolicyBlocked (same RecipientId, different MessageId -> distinct outcome)
        // Note: 2026-12-28T23:30:00-02:00 is 2026-12-29T01:30:00Z -> Day 2 in UTC!
        Assert.True(ledger.Append(MakeEvent(
            TenantAlpha, "msg_1", "rcp_1", "atm_1",
            DeliveryEventType.NotAcceptedTransient,
            DayOneStart.AddHours(1),
            DeliveryProvenanceClass.ServerObserved,
            "mailer-worker", "src_1")).Appended);

        Assert.True(ledger.Append(MakeEvent(
            TenantAlpha, "msg_1", "rcp_1", "atm_2",
            DeliveryEventType.AcceptedByTransport,
            DayOneStart.AddHours(2),
            DeliveryProvenanceClass.ServerObserved,
            "mailer-worker", "src_2")).Appended);

        Assert.True(ledger.Append(MakeEvent(
            TenantAlpha, "msg_1", "rcp_1", "atm_2",
            DeliveryEventType.RemoteAccepted,
            DayOneStart.AddHours(3),
            DeliveryProvenanceClass.TransportRemote,
            "ses-feedback", "src_3")).Appended);

        Assert.True(ledger.Append(MakeEvent(
            TenantAlpha, "msg_1", "rcp_2", "atm_3",
            DeliveryEventType.NotAcceptedPermanent,
            DayOneStart.AddHours(4),
            DeliveryProvenanceClass.ServerObserved,
            "mailer-worker", "src_4")).Appended);

        Assert.True(ledger.Append(MakeEvent(
            TenantAlpha, "msg_2", "rcp_1", "atm_4",
            DeliveryEventType.PolicyBlocked,
            DayOneStart.AddHours(5),
            DeliveryProvenanceClass.ServerObserved,
            "mailer-worker", "src_5")).Appended);

        // Positive offset that crosses UTC midnight into 2026-12-29
        DateTimeOffset dayTwoWithOffset = DateTimeOffset.Parse(
            "2026-12-28T23:30:00-02:00",
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);

        Assert.True(ledger.Append(MakeEvent(
            TenantAlpha, "msg_3", "rcp_3", "atm_5",
            DeliveryEventType.AcceptedByTransport,
            dayTwoWithOffset,
            DeliveryProvenanceClass.ServerObserved,
            "mailer-worker", "src_6")).Appended);

        KpiRollupResult result = KpiRollup.Calculate(ledger, KpiCoverage.Complete);

        Assert.Equal(KpiCoverage.Complete, result.OverallCoverage);
        Assert.False(result.HasUnknownCoverage);
        Assert.Equal(2, result.DailyRollups.Count);

        DailyRecipientKpi day1 = result.DailyRollups[0];
        Assert.Equal(TenantAlpha, day1.TenantId);
        Assert.Equal(new DateOnly(2026, 12, 28), day1.UtcDate);
        Assert.Equal(5, day1.TotalEventCount);
        Assert.Equal(5, day1.TrustedEventCount);
        Assert.Equal(0, day1.QuarantinedEventCount);
        Assert.Equal(3, day1.UniqueRecipientOutcomes);
        Assert.Equal(2, day1.DistinctRecipients);
        Assert.Equal(1, day1.AcceptedCount);
        Assert.Equal(1, day1.AcceptedDenominator);
        Assert.Equal(0, day1.NotAcceptedTransientCount);
        Assert.Equal(1, day1.NotAcceptedPermanentCount);
        Assert.Equal(1, day1.PolicyBlockedCount);
        Assert.Equal(0, day1.UnknownOutcomeCount);
        Assert.Equal(0, day1.NoSubmissionOutcomeCount);
        Assert.Equal(1, day1.RemoteAcceptedCount);
        Assert.True(day1.OutcomesReconcile);

        DailyRecipientKpi day2 = result.DailyRollups[1];
        Assert.Equal(new DateOnly(2026, 12, 29), day2.UtcDate);
        Assert.Equal(1, day2.UniqueRecipientOutcomes);
        Assert.Equal(1, day2.AcceptedDenominator);
        Assert.True(day2.OutcomesReconcile);
    }

    [Fact]
    public void Computes_Source_Specific_Complaint_Rates_And_Deduplicates_Repeated_Complaints()
    {
        List<DeliveryEvent> events =
        [
            MakeEvent(TenantAlpha, "msg_1", "rcp_1", "atm_1", DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(10), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "w_1"),
            MakeEvent(TenantAlpha, "msg_1", "rcp_2", "atm_2", DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(11), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "w_2"),
            MakeEvent(TenantAlpha, "msg_1", "rcp_3", "atm_3", DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(12), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "w_3"),
            MakeEvent(TenantAlpha, "msg_1", "rcp_4", "atm_4", DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(13), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "w_4"),

            // Two complaint events from ses-feedback for the same (msg_1, rcp_1) -> counted once
            MakeEvent(TenantAlpha, "msg_1", "rcp_1", "atm_1", DeliveryEventType.Complaint, DayOneStart.AddMinutes(20), DeliveryProvenanceClass.TransportRemote, "ses-feedback", "ses_1"),
            MakeEvent(TenantAlpha, "msg_1", "rcp_1", "atm_1", DeliveryEventType.Complaint, DayOneStart.AddMinutes(21), DeliveryProvenanceClass.TransportRemote, "ses-feedback", "ses_2"),

            // One complaint from postal-webhook for (msg_1, rcp_2)
            MakeEvent(TenantAlpha, "msg_1", "rcp_2", "atm_2", DeliveryEventType.Complaint, DayOneStart.AddMinutes(22), DeliveryProvenanceClass.TransportRemote, "postal-webhook", "pst_1"),

            // Quarantined complaint from forged source must not be counted in rates
            MakeEvent(
                TenantAlpha, "msg_1", "rcp_3", null, DeliveryEventType.Complaint,
                DayOneStart.AddMinutes(23), DeliveryProvenanceClass.TransportRemote,
                "forged-source", "frg_1", quarantined: true, quarantineReason: DeliveryQuarantineReasons.UnknownSourceNamespace)
        ];

        KpiRollupResult result = KpiRollup.Calculate(events, KpiCoverage.Complete);
        DailyRecipientKpi day = Assert.Single(result.DailyRollups);

        Assert.Equal(4, day.AcceptedDenominator);
        Assert.Equal(2, day.ComplaintCount);
        Assert.Equal(0.5m, day.OverallComplaintRate);
        Assert.Equal(1, day.QuarantinedEventCount);
        Assert.Equal(KpiCoverage.Partial, day.Coverage);

        Assert.Equal(2, day.SourceComplaintRates.Count);
        Assert.Equal("postal-webhook", day.SourceComplaintRates[0].SourceNamespace);
        Assert.Equal(1, day.SourceComplaintRates[0].ComplaintCount);
        Assert.Equal(4, day.SourceComplaintRates[0].AcceptedDenominator);
        Assert.Equal(0.25m, day.SourceComplaintRates[0].ComplaintRate);

        Assert.Equal("ses-feedback", day.SourceComplaintRates[1].SourceNamespace);
        Assert.Equal(1, day.SourceComplaintRates[1].ComplaintCount);
        Assert.Equal(4, day.SourceComplaintRates[1].AcceptedDenominator);
        Assert.Equal(0.25m, day.SourceComplaintRates[1].ComplaintRate);
    }

    [Fact]
    public void Zero_Accepted_Denominator_Keeps_Complaint_Rate_Null_With_Counts_Visible()
    {
        List<DeliveryEvent> events =
        [
            MakeEvent(TenantAlpha, "msg_1", "rcp_1", "atm_1", DeliveryEventType.NotAcceptedPermanent, DayOneStart.AddMinutes(5), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "w_1"),
            MakeEvent(TenantAlpha, "msg_0", "rcp_9", "atm_0", DeliveryEventType.Complaint, DayOneStart.AddMinutes(10), DeliveryProvenanceClass.TransportRemote, "ses-feedback", "ses_late_1")
        ];

        KpiRollupResult result = KpiRollup.Calculate(events, KpiCoverage.Complete);
        DailyRecipientKpi day = Assert.Single(result.DailyRollups);

        Assert.Equal(0, day.AcceptedDenominator);
        Assert.Equal(1, day.ComplaintCount);
        Assert.Null(day.OverallComplaintRate);
        SourceComplaintRate sesRate = Assert.Single(day.SourceComplaintRates);
        Assert.Equal("ses-feedback", sesRate.SourceNamespace);
        Assert.Equal(1, sesRate.ComplaintCount);
        Assert.Equal(0, sesRate.AcceptedDenominator);
        Assert.Null(sesRate.ComplaintRate);
        Assert.True(day.OutcomesReconcile);
    }

    [Fact]
    public void Explicit_Unknown_Coverage_Is_Preserved_By_Default_And_On_Unknown_Outcomes()
    {
        List<DeliveryEvent> events =
        [
            MakeEvent(TenantAlpha, "msg_1", "rcp_1", "atm_1", DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(5), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "w_1"),
            MakeEvent(TenantAlpha, "msg_1", "rcp_2", "atm_2", DeliveryEventType.Unknown, DayOneStart.AddMinutes(6), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "w_2")
        ];

        // Default coverage without explicit Complete stays Unknown
        KpiRollupResult defaultResult = KpiRollup.Calculate(events);
        Assert.Equal(KpiCoverage.Unknown, defaultResult.OverallCoverage);
        Assert.True(defaultResult.HasUnknownCoverage);
        DailyRecipientKpi defaultDay = Assert.Single(defaultResult.DailyRollups);
        Assert.Equal(KpiCoverage.Unknown, defaultDay.Coverage);
        Assert.Equal(1, defaultDay.UnknownOutcomeCount);
        Assert.True(defaultDay.HasUnknownCoverage);
        Assert.True(defaultDay.OutcomesReconcile);

        // Even if caller declares Complete, an Unknown submission outcome downgrades coverage to Partial
        KpiRollupResult declaredComplete = KpiRollup.Calculate(events, KpiCoverage.Complete);
        Assert.Equal(KpiCoverage.Partial, declaredComplete.OverallCoverage);
        Assert.True(declaredComplete.HasUnknownCoverage);
        Assert.Contains("unknownOutcomes=1", declaredComplete.DailyRollups[0].CoverageReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_And_Tenant_Separated_Inputs_Behave_Deterministically()
    {
        KpiRollupResult empty = KpiRollup.Calculate(Array.Empty<DeliveryEvent>());
        Assert.Empty(empty.DailyRollups);
        Assert.Equal(KpiCoverage.Unknown, empty.OverallCoverage);
        Assert.True(empty.HasUnknownCoverage);

        List<DeliveryEvent> multiTenant =
        [
            MakeEvent(TenantBeta, "msg_b", "rcp_1", "atm_b", DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(1), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "b_1"),
            MakeEvent(TenantAlpha, "msg_a", "rcp_1", "atm_a", DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(2), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "a_1")
        ];

        KpiRollupResult separated = KpiRollup.Calculate(multiTenant, KpiCoverage.Complete);
        Assert.Equal(2, separated.DailyRollups.Count);
        Assert.Equal(TenantAlpha, separated.DailyRollups[0].TenantId);
        Assert.Equal(TenantBeta, separated.DailyRollups[1].TenantId);
        Assert.All(separated.DailyRollups, d => Assert.True(d.OutcomesReconcile));
    }

    private static DeliveryEvent MakeEvent(
        string tenantId,
        string messageId,
        string recipientId,
        string? attemptId,
        DeliveryEventType type,
        DateTimeOffset occurredAt,
        DeliveryProvenanceClass provenance,
        string sourceNamespace,
        string sourceEventId,
        bool quarantined = false,
        string? quarantineReason = null) =>
        new()
        {
            EventId = $"evt_{sourceNamespace}_{sourceEventId}",
            TenantId = tenantId,
            MessageId = messageId,
            RecipientId = recipientId,
            AttemptId = attemptId,
            RouteVersionId = "rv_fixture_1",
            Type = type,
            OccurredAt = occurredAt,
            ObservedAt = occurredAt.AddSeconds(1),
            ProvenanceClass = provenance,
            SourceNamespace = sourceNamespace,
            SourceEventId = sourceEventId,
            Quarantined = quarantined,
            QuarantineReason = quarantineReason
        };
}

/// <summary>
/// Persisted PostgreSQL read-path integration tests for MLR-0168: verifies that
/// <see cref="KpiRollupStore"/> and <see cref="KpiRollup.CalculateAsync"/> reconcile daily
/// unique outcomes and accepted denominators, preserve source-specific complaint rates,
/// enforce tenant/app and UTC date bounds, and retain explicit unknown/partial coverage when
/// quarantined or empty evidence is read. Runs on the existing isolated PostgreSQL fixture.
/// </summary>
public sealed class KpiRollupTestsPersistence : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset DayOneStart = DateTimeOffset.Parse(
        "2026-12-28T00:00:00Z",
        CultureInfo.InvariantCulture,
        DateTimeStyles.RoundtripKind);

    private readonly IntakeMigrationFixture _fixture;

    public KpiRollupTestsPersistence(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        if (!await TableExistsAsync("mailer_delivery_events"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("007_events.sql"));
        }

        await _fixture.ExecuteAsync("DELETE FROM mailer_delivery_events;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Persisted_ReadPath_Reconciles_Daily_Outcomes_Source_Rates_And_App_Isolation()
    {
        var acme = TenantId.Create("acme");
        var globex = TenantId.Create("globex");
        var billing = AppId.Create("billing");
        var alerts = AppId.Create("alerts");

        var msgBilling1 = Guid.NewGuid();
        var msgBilling2 = Guid.NewGuid();
        var msgAlerts = Guid.NewGuid();
        var msgGlobex = Guid.NewGuid();

        var rcpt1 = Guid.NewGuid();
        var rcpt2 = Guid.NewGuid();
        var rcpt3 = Guid.NewGuid();
        var rcptAlerts = Guid.NewGuid();
        var rcptGlobex = Guid.NewGuid();

        await SeedMessageAndRecipientAsync("acme", "billing", "transactional", msgBilling1, rcpt1, "r1@invalid.test");
        await SeedRecipientAsync(msgBilling1, rcpt2, 2, "r2@invalid.test");
        await SeedMessageAndRecipientAsync("acme", "billing", "transactional", msgBilling2, rcpt3, "r3@invalid.test");
        await SeedMessageAndRecipientAsync("acme", "alerts", "transactional", msgAlerts, rcptAlerts, "alerts@invalid.test");
        await SeedMessageAndRecipientAsync("globex", "billing", "transactional", msgGlobex, rcptGlobex, "globex@invalid.test");

        // Day 1 (2026-12-28 UTC) in acme/billing:
        // - (msgBilling1, rcpt1): transient failure then AcceptedByTransport + 2 ses-feedback complaints (deduped to 1)
        // - (msgBilling1, rcpt2): AcceptedByTransport + 1 postal-webhook complaint
        // - (msgBilling2, rcpt3): NotAcceptedPermanent
        // Day 2 (2026-12-29 UTC) in acme/billing:
        // - (msgBilling2, rcpt3): AcceptedByTransport (should be excluded when filtering to Day 1 only)
        await InsertEventAsync("evt_1", "acme", msgBilling1, rcpt1, Guid.NewGuid(), DeliveryEventType.NotAcceptedTransient, DayOneStart.AddHours(1), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "s1");
        await InsertEventAsync("evt_2", "acme", msgBilling1, rcpt1, Guid.NewGuid(), DeliveryEventType.AcceptedByTransport, DayOneStart.AddHours(2), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "s2");
        await InsertEventAsync("evt_3", "acme", msgBilling1, rcpt1, Guid.NewGuid(), DeliveryEventType.Complaint, DayOneStart.AddHours(3), DeliveryProvenanceClass.TransportRemote, "ses-feedback", "s3");
        await InsertEventAsync("evt_4", "acme", msgBilling1, rcpt1, Guid.NewGuid(), DeliveryEventType.Complaint, DayOneStart.AddHours(4), DeliveryProvenanceClass.TransportRemote, "ses-feedback", "s4");
        await InsertEventAsync("evt_5", "acme", msgBilling1, rcpt2, Guid.NewGuid(), DeliveryEventType.AcceptedByTransport, DayOneStart.AddHours(5), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "s5");
        await InsertEventAsync("evt_6", "acme", msgBilling1, rcpt2, Guid.NewGuid(), DeliveryEventType.Complaint, DayOneStart.AddHours(6), DeliveryProvenanceClass.TransportRemote, "postal-webhook", "s6");
        await InsertEventAsync("evt_7", "acme", msgBilling2, rcpt3, Guid.NewGuid(), DeliveryEventType.NotAcceptedPermanent, DayOneStart.AddHours(7), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "s7");

        await InsertEventAsync("evt_8", "acme", msgBilling2, rcpt3, Guid.NewGuid(), DeliveryEventType.AcceptedByTransport, DayOneStart.AddDays(1).AddHours(1), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "s8");

        // Foreign app and foreign tenant events on Day 1 must be isolated out
        await InsertEventAsync("evt_alerts", "acme", msgAlerts, rcptAlerts, Guid.NewGuid(), DeliveryEventType.AcceptedByTransport, DayOneStart.AddHours(2), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "sa1");
        await InsertEventAsync("evt_globex", "globex", msgGlobex, rcptGlobex, Guid.NewGuid(), DeliveryEventType.AcceptedByTransport, DayOneStart.AddHours(2), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "sg1");

        await using var context = _fixture.CreateContext();
        var store = new KpiRollupStore(context);

        var day1Query = KpiRollupQuery.Create(acme, billing, new DateOnly(2026, 12, 28), new DateOnly(2026, 12, 28));
        var result = await KpiRollup.CalculateAsync(ct => store.ReadEventsAsync(day1Query, ct), KpiCoverage.Complete);

        Assert.Equal(KpiCoverage.Complete, result.OverallCoverage);
        Assert.False(result.HasUnknownCoverage);
        var day = Assert.Single(result.DailyRollups);
        Assert.Equal("acme", day.TenantId);
        Assert.Equal(new DateOnly(2026, 12, 28), day.UtcDate);
        Assert.Equal(3, day.UniqueRecipientOutcomes);
        Assert.Equal(2, day.AcceptedDenominator);
        Assert.Equal(1, day.NotAcceptedPermanentCount);
        Assert.True(day.OutcomesReconcile);
        Assert.Equal(2, day.ComplaintCount);
        Assert.Equal(1.0m, day.OverallComplaintRate);
        Assert.Equal(2, day.SourceComplaintRates.Count);
        Assert.Equal("postal-webhook", day.SourceComplaintRates[0].SourceNamespace);
        Assert.Equal(0.5m, day.SourceComplaintRates[0].ComplaintRate);
        Assert.Equal("ses-feedback", day.SourceComplaintRates[1].SourceNamespace);
        Assert.Equal(0.5m, day.SourceComplaintRates[1].ComplaintRate);

        // Tenant-wide query without app filter sees both billing and alerts across both days
        var tenantAllQuery = KpiRollupQuery.Create(acme);
        var tenantAll = await KpiRollup.CalculateAsync(ct => store.ReadEventsAsync(tenantAllQuery, ct));
        Assert.Equal(KpiCoverage.Unknown, tenantAll.OverallCoverage);
        Assert.True(tenantAll.HasUnknownCoverage);
        Assert.Equal(2, tenantAll.DailyRollups.Count);
        Assert.Equal(3, tenantAll.DailyRollups[0].AcceptedDenominator);
        Assert.Equal(1, tenantAll.DailyRollups[1].AcceptedDenominator);
    }

    [Fact]
    public async Task Persisted_Quarantined_And_Empty_Reads_Retain_Explicit_Unknown_Coverage()
    {
        var acme = TenantId.Create("acme");
        var billing = AppId.Create("billing");
        var msgId = Guid.NewGuid();
        var rcptId = Guid.NewGuid();

        await SeedMessageAndRecipientAsync("acme", "billing", "transactional", msgId, rcptId, "q@invalid.test");

        await using var context = _fixture.CreateContext();
        var store = new KpiRollupStore(context);

        // Empty persisted read retains Unknown even if caller requests Complete
        var emptyResult = await KpiRollup.CalculateAsync(
            ct => store.ReadEventsAsync(KpiRollupQuery.Create(acme, billing), ct),
            KpiCoverage.Complete);
        Assert.Empty(emptyResult.DailyRollups);
        Assert.Equal(KpiCoverage.Unknown, emptyResult.OverallCoverage);
        Assert.True(emptyResult.HasUnknownCoverage);

        // Only quarantined evidence on Day 1 -> Unknown coverage
        await InsertEventAsync(
            "evt_q1", "acme", msgId, rcptId, null,
            DeliveryEventType.Complaint, DayOneStart.AddHours(1),
            DeliveryProvenanceClass.TransportRemote, "forged-source", "fq1",
            quarantined: true, quarantineReason: DeliveryQuarantineReasons.UnknownSourceNamespace);

        var quarantinedOnly = await KpiRollup.CalculateAsync(
            ct => store.ReadEventsAsync(KpiRollupQuery.Create(acme, billing), ct),
            KpiCoverage.Complete);
        var day = Assert.Single(quarantinedOnly.DailyRollups);
        Assert.Equal(1, day.QuarantinedEventCount);
        Assert.Equal(0, day.AcceptedDenominator);
        Assert.Equal(0, day.ComplaintCount);
        Assert.Equal(KpiCoverage.Unknown, day.Coverage);
        Assert.Equal(KpiCoverage.Unknown, quarantinedOnly.OverallCoverage);
        Assert.True(quarantinedOnly.HasUnknownCoverage);
    }

    [Fact]
    public async Task KpiRollupStore_And_Query_Reject_Invalid_Inputs()
    {
        Assert.Throws<ArgumentException>(() => KpiRollupQuery.Create(default));
        Assert.Throws<ArgumentException>(() => KpiRollupQuery.Create(TenantId.Create("acme"), app: default(AppId)));
        Assert.Throws<ArgumentException>(() => KpiRollupQuery.Create(
            TenantId.Create("acme"),
            fromUtcDate: new DateOnly(2026, 12, 29),
            toUtcDate: new DateOnly(2026, 12, 28)));
        Assert.Throws<ArgumentNullException>(() => new KpiRollupStore(null!));

        await using var context = _fixture.CreateContext();
        var store = new KpiRollupStore(context);
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.ReadEventsAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => KpiRollup.CalculateAsync(null!));
    }

    private async Task<bool> TableExistsAsync(string tableName)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT to_regclass(@name) IS NOT NULL", conn);
        cmd.Parameters.AddWithValue("name", tableName);
        return (bool)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task SeedMessageAndRecipientAsync(
        string tenantId,
        string appId,
        string streamId,
        Guid messageId,
        Guid recipientId,
        string address)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        await using (var cmd = new NpgsqlCommand(
            "INSERT INTO mailer_tenants (tenant_id, created_at) VALUES (@t, now()) ON CONFLICT DO NOTHING", conn))
        {
            cmd.Parameters.AddWithValue("t", tenantId);
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var cmd = new NpgsqlCommand(
            "INSERT INTO mailer_applications (tenant_id, app_id, created_at) VALUES (@t, @a, now()) ON CONFLICT DO NOTHING", conn))
        {
            cmd.Parameters.AddWithValue("t", tenantId);
            cmd.Parameters.AddWithValue("a", appId);
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var cmd = new NpgsqlCommand(
            "INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) VALUES (@t, @a, @s, now()) ON CONFLICT DO NOTHING", conn))
        {
            cmd.Parameters.AddWithValue("t", tenantId);
            cmd.Parameters.AddWithValue("a", appId);
            cmd.Parameters.AddWithValue("s", streamId);
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO mailer_messages
                (id, tenant_id, app_id, stream_id, template_id, template_version, content_hash, variables, expires_at, created_at)
            VALUES (@id, @t, @a, @s, 'welcome', 1, repeat('a', 64), '{}', now() + interval '1 day', now())
            """, conn))
        {
            cmd.Parameters.AddWithValue("id", messageId);
            cmd.Parameters.AddWithValue("t", tenantId);
            cmd.Parameters.AddWithValue("a", appId);
            cmd.Parameters.AddWithValue("s", streamId);
            await cmd.ExecuteNonQueryAsync();
        }

        await SeedRecipientAsync(messageId, recipientId, 1, address);
    }

    private async Task SeedRecipientAsync(Guid messageId, Guid recipientId, int sequence, string address)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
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

    private async Task InsertEventAsync(
        string eventId,
        string tenantId,
        Guid messageId,
        Guid recipientId,
        Guid? attemptId,
        DeliveryEventType type,
        DateTimeOffset occurredAt,
        DeliveryProvenanceClass provenance,
        string sourceNamespace,
        string sourceEventId,
        bool quarantined = false,
        string? quarantineReason = null)
    {
        var deliveryEvent = new DeliveryEvent
        {
            EventId = eventId,
            SchemaVersion = DeliveryEventSchemaVersion.Value,
            TenantId = tenantId,
            MessageId = messageId.ToString(),
            RecipientId = recipientId.ToString(),
            AttemptId = quarantined ? null : attemptId?.ToString(),
            RouteVersionId = "rv_fixture_1",
            Type = type,
            OccurredAt = occurredAt,
            ObservedAt = occurredAt.AddSeconds(1),
            ProvenanceClass = provenance,
            SourceNamespace = sourceNamespace,
            SourceEventId = sourceEventId,
            Quarantined = quarantined,
            QuarantineReason = quarantined ? quarantineReason : null
        };

        var row = DeliveryEventRow.CreateRow(deliveryEvent, occurredAt.AddSeconds(1));
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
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
}
