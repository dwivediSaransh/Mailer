using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused integration coverage for <see cref="RetentionStore"/> and migration 010
/// (<c>mailer_rendered_payloads</c> and <c>mailer_retention_audit</c>): transactional payload-only
/// expiry and redacted audit, preservation of minimal message/recipient/outbox/idempotency/event/
/// suppression facts, multi-recipient latest-terminal anchor, retry safety and concurrent race
/// idempotency, atomic rollback on audit failure, fail-closed revalidation (missing/invalid policy,
/// non-UTC clock, holds, active leases, unsettled/unknown states, missing/contradictory timestamps,
/// scope mismatch), and append-only audit immutability. Runs on the isolated PostgreSQL fixture;
/// synthetic data only, no live mail or host job.
/// </summary>
public sealed class RetentionStoreTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan ExplicitTtl = TimeSpan.FromDays(7);
    private static readonly Scope AcmeScope = Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));
    private static readonly Scope GlobexScope = Scope.Create(
        TenantId.Create("globex"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    private readonly IntakeMigrationFixture _fixture;

    public RetentionStoreTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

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
    public async Task ForwardScopeConstraintPreservesLegacyRowsAndProtectsNewPayloads()
    {
        var renderedAt = Now.AddDays(-8);
        var recipients = new[] { (OutboxState.Sent, (DateTimeOffset?)Now.AddDays(-7).AddMinutes(-5), (Guid?)null) };
        var legacyId = await SeedMessageWithRecipientsAsync(AcmeScope, renderedAt, recipients);
        var freshId = await SeedMessageWithRecipientsAsync(AcmeScope, renderedAt, recipients);
        await _fixture.ExecuteAsync($"""
            UPDATE mailer_rendered_payloads SET tenant_id = 'globex' WHERE message_id = '{legacyId}';
            DELETE FROM mailer_rendered_payloads WHERE message_id = '{freshId}';
            """);

        // The old independent foreign keys accepted a wrong tenant. Migration 023 preserves that
        // row for remediation and protects new writes without making the legacy payload readable.
        await _fixture.ExecuteAsync(_fixture.ReadMigration("023_rendered_payload_message_scope.sql"));
        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);
        foreach (var scope in new[] { AcmeScope, GlobexScope })
        {
            Assert.False(await store.HasEncryptedPayloadAsync(legacyId, scope));
            Assert.Null(await store.ReadEncryptedPayloadAsync(legacyId, scope));
            var refusal = await store.ExpireEligiblePayloadAsync(legacyId, scope, ExplicitTtl, new FixedTimeProvider(Now));
            Assert.Equal(RetentionExpiryBlockReason.ScopeMismatch, refusal.Reason);
            Assert.Empty(await store.GetAuditForMessageAsync(legacyId, scope));
        }

        Assert.Equal(1, await _fixture.ScalarAsync<int>(
            $"SELECT count(*)::int FROM mailer_rendered_payloads WHERE message_id = '{legacyId}';"));
        byte[] ciphertext = [2, 5, 7, 11];
        const string reference = "fixture:v1";
        var foreign = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.StoreEncryptedPayloadAsync(freshId, GlobexScope, ciphertext, reference, renderedAt));
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.StoreEncryptedPayloadAsync(Guid.NewGuid(), AcmeScope, ciphertext, reference, renderedAt));
        Assert.Equal(missing.Message, foreign.Message);
        Assert.Null(await store.ReadEncryptedPayloadAsync(freshId, AcmeScope));
        Assert.Null(await store.ReadEncryptedPayloadAsync(freshId, GlobexScope));

        await _fixture.AssertSqlStateAsync(() => _fixture.ExecuteAsync($"""
            INSERT INTO mailer_rendered_payloads
                (message_id, tenant_id, app_id, stream_id, encrypted_payload, key_id, rendered_at, created_at)
            VALUES ('{freshId}', 'globex', 'billing', 'transactional',
                decode('0102', 'hex'), 'fixture:v1', now(), now());
            """), PostgresErrorCodes.ForeignKeyViolation);

        await store.StoreEncryptedPayloadAsync(freshId, AcmeScope, ciphertext, reference, renderedAt);
        await _fixture.AssertSqlStateAsync(() =>
            store.StoreEncryptedPayloadAsync(freshId, AcmeScope, ciphertext, reference, renderedAt), PostgresErrorCodes.UniqueViolation);
        await _fixture.AssertSqlStateAsync(() => _fixture.ExecuteAsync($"""
            UPDATE mailer_rendered_payloads SET tenant_id = 'globex' WHERE message_id = '{freshId}';
            """), PostgresErrorCodes.ForeignKeyViolation);

        Assert.True(await store.HasEncryptedPayloadAsync(freshId, AcmeScope));
        Assert.False(await store.HasEncryptedPayloadAsync(freshId, GlobexScope));
        Assert.Null(await store.ReadEncryptedPayloadAsync(freshId, GlobexScope));
        Assert.Null(await store.ReadEncryptedPayloadAsync(freshId, default));
        var payload = Assert.IsType<EncryptedRenderedPayload>(await store.ReadEncryptedPayloadAsync(freshId, AcmeScope));
        Assert.Equal(ciphertext, payload.Ciphertext.ToArray());
        Assert.Equal(reference, payload.KeyId);
        Assert.Equal(renderedAt, payload.RenderedAt);

        var expired = await store.ExpireEligiblePayloadAsync(freshId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now));
        Assert.Equal(RetentionExpiryStatus.Expired, expired.Status);
        Assert.Single(await store.GetAuditForMessageAsync(freshId, AcmeScope));
        Assert.Null(await store.ReadEncryptedPayloadAsync(freshId, AcmeScope));
    }

    [Fact]
    public async Task Eligible_Payload_Expires_Transactionally_And_Preserves_Minimal_Facts()
    {
        DateTimeOffset renderedAt = Now.AddDays(-8);
        DateTimeOffset terminalAt = Now.AddDays(-7).AddMinutes(-5);
        Guid messageId = await SeedMessageWithRecipientsAsync(
            AcmeScope,
            renderedAt,
            new[] { (OutboxState.Sent, (DateTimeOffset?)terminalAt, (Guid?)null) },
            includeIdempotency: true,
            includeSuppression: true);

        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);

        RetentionExpiryResult result = await store.ExpireEligiblePayloadAsync(
            messageId,
            AcmeScope,
            ExplicitTtl,
            new FixedTimeProvider(Now));

        Assert.Equal(RetentionExpiryStatus.Expired, result.Status);
        Assert.Equal(RetentionExpiryBlockReason.None, result.Reason);
        Assert.Equal(terminalAt, result.AnchorTimestamp);
        Assert.Equal(Now - ExplicitTtl, result.CutoffTimestamp);
        Assert.NotNull(result.Audit);
        Assert.Equal(RetentionStore.ExpiredPayloadAction, result.Audit!.Action);
        Assert.Equal(messageId, result.Audit.MessageId);
        Assert.Equal(AcmeScope, result.Audit.Scope);
        Assert.Equal(Now, result.Audit.RecordedAt);
        Assert.DoesNotContain("synthetic-secret-body", result.Audit.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fixture.invalid", result.Audit.Reason, StringComparison.OrdinalIgnoreCase);

        Assert.False(await store.HasEncryptedPayloadAsync(messageId, AcmeScope));
        Assert.Equal(0L, await CountAsync("mailer_rendered_payloads", messageId));
        Assert.Equal(1L, await CountAsync("mailer_retention_audit", messageId));
        Assert.Equal(1L, await CountMessagesAsync(messageId));
        Assert.Equal(1L, await CountAsync("mailer_recipients", messageId));
        Assert.Equal(1L, await CountAsync("mailer_outbox", messageId));
        Assert.Equal(1L, await CountAsync("mailer_idempotency", messageId));
        Assert.Equal(1L, await CountAsync("mailer_delivery_events", messageId));
        Assert.Equal(1L, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_suppressions;"));

        IReadOnlyList<RetentionAuditRecord> audits = await store.GetAuditForMessageAsync(messageId, AcmeScope);
        Assert.Single(audits);
        Assert.Equal(result.Audit, audits[0]);
    }

    [Fact]
    public async Task Multi_Recipient_Uses_Latest_Terminal_Time_As_Anchor_And_Retains_Until_Cutoff()
    {
        DateTimeOffset renderedAt = Now.AddDays(-10);
        DateTimeOffset firstTerminal = Now.AddDays(-8);
        DateTimeOffset secondTerminal = Now.AddDays(-7).AddMicroseconds(1); // 1 microsecond inside 7-day window

        Guid messageId = await SeedMessageWithRecipientsAsync(
            AcmeScope,
            renderedAt,
            new[]
            {
                (OutboxState.Sent, (DateTimeOffset?)firstTerminal, (Guid?)null),
                (OutboxState.Failed, (DateTimeOffset?)secondTerminal, (Guid?)null)
            });

        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);

        RetentionExpiryResult retained = await store.ExpireEligiblePayloadAsync(
            messageId,
            AcmeScope,
            ExplicitTtl,
            new FixedTimeProvider(Now));

        Assert.Equal(RetentionExpiryStatus.Retained, retained.Status);
        Assert.Equal(RetentionExpiryBlockReason.NotYetExpired, retained.Reason);
        Assert.Equal(secondTerminal, retained.AnchorTimestamp);
        Assert.Null(retained.Audit);
        Assert.True(await store.HasEncryptedPayloadAsync(messageId, AcmeScope));
        Assert.Equal(0L, await CountAsync("mailer_retention_audit", messageId));

        RetentionExpiryResult expired = await store.ExpireEligiblePayloadAsync(
            messageId,
            AcmeScope,
            ExplicitTtl,
            new FixedTimeProvider(Now.AddMicroseconds(1)));

        Assert.Equal(RetentionExpiryStatus.Expired, expired.Status);
        Assert.Equal(secondTerminal, expired.AnchorTimestamp);
        Assert.False(await store.HasEncryptedPayloadAsync(messageId, AcmeScope));
        Assert.Equal(1L, await CountAsync("mailer_retention_audit", messageId));
    }

    [Fact]
    public async Task Retry_After_Expiry_Is_Idempotent_And_Concurrent_Expiry_Audits_Once()
    {
        DateTimeOffset renderedAt = Now.AddDays(-9);
        DateTimeOffset terminalAt = Now.AddDays(-7);

        Guid seqMessageId = await SeedMessageWithRecipientsAsync(
            AcmeScope,
            renderedAt,
            new[] { (OutboxState.Sent, (DateTimeOffset?)terminalAt, (Guid?)null) });

        await using (var context = _fixture.CreateContext())
        {
            var store = new RetentionStore(context);
            RetentionExpiryResult first = await store.ExpireEligiblePayloadAsync(
                seqMessageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now));
            RetentionExpiryResult replay = await store.ExpireEligiblePayloadAsync(
                seqMessageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now.AddMinutes(5)));

            Assert.Equal(RetentionExpiryStatus.Expired, first.Status);
            Assert.Equal(RetentionExpiryStatus.AlreadyExpired, replay.Status);
            Assert.Equal(first.Audit!.Id, replay.Audit!.Id);
            Assert.Equal(1L, await CountAsync("mailer_retention_audit", seqMessageId));
        }

        Guid raceMessageId = await SeedMessageWithRecipientsAsync(
            AcmeScope,
            renderedAt,
            new[] { (OutboxState.Sent, (DateTimeOffset?)terminalAt, (Guid?)null) });

        await using var ctx1 = _fixture.CreateContext();
        await using var ctx2 = _fixture.CreateContext();
        var store1 = new RetentionStore(ctx1);
        var store2 = new RetentionStore(ctx2);

        RetentionExpiryResult[] results = await Task.WhenAll(
            store1.ExpireEligiblePayloadAsync(raceMessageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now)),
            store2.ExpireEligiblePayloadAsync(raceMessageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now)));

        Assert.Single(results, r => r.Status == RetentionExpiryStatus.Expired);
        Assert.Single(results, r => r.Status == RetentionExpiryStatus.AlreadyExpired);
        Assert.Equal(1L, await CountAsync("mailer_retention_audit", raceMessageId));
        Assert.Equal(0L, await CountAsync("mailer_rendered_payloads", raceMessageId));
    }

    [Fact]
    public async Task Atomic_Rollback_Preserves_Payload_When_Audit_Insert_Fails()
    {
        DateTimeOffset renderedAt = Now.AddDays(-9);
        DateTimeOffset terminalAt = Now.AddDays(-8);
        Guid messageId = await SeedMessageWithRecipientsAsync(
            AcmeScope,
            renderedAt,
            new[] { (OutboxState.Sent, (DateTimeOffset?)terminalAt, (Guid?)null) });

        await _fixture.ExecuteAsync(
            """
            CREATE OR REPLACE FUNCTION mailer_test_fail_retention_audit()
            RETURNS trigger
            LANGUAGE plpgsql
            AS $$
            BEGIN
                RAISE EXCEPTION 'simulated audit failure';
            END;
            $$;

            CREATE TRIGGER trg_mailer_test_fail_retention_audit
            BEFORE INSERT ON mailer_retention_audit
            FOR EACH ROW EXECUTE FUNCTION mailer_test_fail_retention_audit();
            """);

        try
        {
            await using var context = _fixture.CreateContext();
            var store = new RetentionStore(context);

            await Assert.ThrowsAsync<PostgresException>(() =>
                store.ExpireEligiblePayloadAsync(messageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now)));
        }
        finally
        {
            await _fixture.ExecuteAsync(
                """
                DROP TRIGGER IF EXISTS trg_mailer_test_fail_retention_audit ON mailer_retention_audit;
                DROP FUNCTION IF EXISTS mailer_test_fail_retention_audit();
                """);
        }

        Assert.Equal(1L, await CountAsync("mailer_rendered_payloads", messageId));
        Assert.Equal(0L, await CountAsync("mailer_retention_audit", messageId));
    }

    [Fact]
    public async Task Held_Record_Fails_Closed_And_Preserves_Payload()
    {
        DateTimeOffset renderedAt = Now.AddDays(-10);
        DateTimeOffset terminalAt = Now.AddDays(-9);
        Guid messageId = await SeedMessageWithRecipientsAsync(
            AcmeScope,
            renderedAt,
            new[] { (OutboxState.Sent, (DateTimeOffset?)terminalAt, (Guid?)null) },
            isHeld: true,
            holdReason: "incident_hold_2026_12");

        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);

        RetentionExpiryResult result = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now));

        Assert.Equal(RetentionExpiryStatus.Blocked, result.Status);
        Assert.Equal(RetentionExpiryBlockReason.HeldRecord, result.Reason);
        Assert.True(await store.HasEncryptedPayloadAsync(messageId, AcmeScope));
        Assert.Equal(0L, await CountAsync("mailer_retention_audit", messageId));
    }

    [Fact]
    public async Task Active_Outbox_Lease_Fails_Closed_And_Preserves_Payload()
    {
        DateTimeOffset renderedAt = Now.AddDays(-10);
        DateTimeOffset terminalAt = Now.AddDays(-9);
        Guid messageId = await SeedMessageWithRecipientsAsync(
            AcmeScope,
            renderedAt,
            new[] { (OutboxState.Sent, (DateTimeOffset?)terminalAt, (Guid?)Guid.NewGuid()) });

        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);

        RetentionExpiryResult result = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now));

        Assert.Equal(RetentionExpiryStatus.Blocked, result.Status);
        Assert.Equal(RetentionExpiryBlockReason.ActiveLease, result.Reason);
        Assert.True(await store.HasEncryptedPayloadAsync(messageId, AcmeScope));
        Assert.Equal(0L, await CountAsync("mailer_retention_audit", messageId));
    }

    [Theory]
    [InlineData(OutboxState.Pending)]
    [InlineData(OutboxState.InProgress)]
    [InlineData(OutboxState.Unknown)]
    public async Task Unsettled_Outbox_State_Fails_Closed_And_Preserves_Payload(OutboxState unsettledState)
    {
        DateTimeOffset renderedAt = Now.AddDays(-10);
        DateTimeOffset terminalAt = Now.AddDays(-9);
        Guid messageId = await SeedMessageWithRecipientsAsync(
            AcmeScope,
            renderedAt,
            new[]
            {
                (OutboxState.Sent, (DateTimeOffset?)terminalAt, (Guid?)null),
                (unsettledState, (DateTimeOffset?)null, (Guid?)null)
            });

        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);

        RetentionExpiryResult result = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now));

        Assert.Equal(RetentionExpiryStatus.Blocked, result.Status);
        Assert.Equal(RetentionExpiryBlockReason.InFlightOrUnsettled, result.Reason);
        Assert.True(await store.HasEncryptedPayloadAsync(messageId, AcmeScope));
        Assert.Equal(0L, await CountAsync("mailer_retention_audit", messageId));
    }

    [Fact]
    public async Task Missing_Or_Invalid_Policy_And_NonUtc_Clock_Fail_Closed()
    {
        DateTimeOffset renderedAt = Now.AddDays(-10);
        DateTimeOffset terminalAt = Now.AddDays(-9);
        Guid messageId = await SeedMessageWithRecipientsAsync(
            AcmeScope,
            renderedAt,
            new[] { (OutboxState.Sent, (DateTimeOffset?)terminalAt, (Guid?)null) });

        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);

        RetentionExpiryResult missingPolicy = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, null, new FixedTimeProvider(Now));
        RetentionExpiryResult zeroTtl = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, TimeSpan.Zero, new FixedTimeProvider(Now));
        RetentionExpiryResult negativeTtl = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, TimeSpan.FromMinutes(-5), new FixedTimeProvider(Now));
        RetentionExpiryResult maxTtl = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, TimeSpan.MaxValue, new FixedTimeProvider(Now));
        RetentionExpiryResult nonUtcClock = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.FromHours(2))));

        Assert.Equal(RetentionExpiryBlockReason.MissingPolicy, missingPolicy.Reason);
        Assert.Equal(RetentionExpiryBlockReason.InvalidPolicy, zeroTtl.Reason);
        Assert.Equal(RetentionExpiryBlockReason.InvalidPolicy, negativeTtl.Reason);
        Assert.Equal(RetentionExpiryBlockReason.InvalidPolicy, maxTtl.Reason);
        Assert.Equal(RetentionExpiryBlockReason.InsufficientTimestampEvidence, nonUtcClock.Reason);

        Assert.True(await store.HasEncryptedPayloadAsync(messageId, AcmeScope));
        Assert.Equal(0L, await CountAsync("mailer_retention_audit", messageId));
    }

    [Fact]
    public async Task Missing_Or_Contradictory_Terminal_Timestamps_Fail_Closed()
    {
        DateTimeOffset renderedAt = Now.AddDays(-10);

        Guid missingTerminalId = await SeedMessageWithRecipientsAsync(
            AcmeScope,
            renderedAt,
            new[] { (OutboxState.Sent, (DateTimeOffset?)null, (Guid?)null) });

        Guid contradictoryTerminalId = await SeedMessageWithRecipientsAsync(
            AcmeScope,
            renderedAt,
            new[] { (OutboxState.Sent, (DateTimeOffset?)renderedAt.AddMinutes(-1), (Guid?)null) });

        Guid futureTerminalId = await SeedMessageWithRecipientsAsync(
            AcmeScope,
            renderedAt,
            new[] { (OutboxState.Sent, (DateTimeOffset?)Now.AddMinutes(1), (Guid?)null) });

        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);

        RetentionExpiryResult missingResult = await store.ExpireEligiblePayloadAsync(
            missingTerminalId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now));
        RetentionExpiryResult contradictoryResult = await store.ExpireEligiblePayloadAsync(
            contradictoryTerminalId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now));
        RetentionExpiryResult futureResult = await store.ExpireEligiblePayloadAsync(
            futureTerminalId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now));

        Assert.All(new[] { missingResult, contradictoryResult, futureResult }, r =>
        {
            Assert.Equal(RetentionExpiryStatus.Blocked, r.Status);
            Assert.Equal(RetentionExpiryBlockReason.InsufficientTimestampEvidence, r.Reason);
        });

        Assert.True(await store.HasEncryptedPayloadAsync(missingTerminalId, AcmeScope));
        Assert.True(await store.HasEncryptedPayloadAsync(contradictoryTerminalId, AcmeScope));
        Assert.True(await store.HasEncryptedPayloadAsync(futureTerminalId, AcmeScope));
    }

    [Fact]
    public async Task Wrong_Scope_Fails_Closed_Before_And_After_Expiry()
    {
        DateTimeOffset renderedAt = Now.AddDays(-10);
        DateTimeOffset terminalAt = Now.AddDays(-9);
        Guid messageId = await SeedMessageWithRecipientsAsync(
            AcmeScope,
            renderedAt,
            new[] { (OutboxState.Sent, (DateTimeOffset?)terminalAt, (Guid?)null) });

        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);

        RetentionExpiryResult foreignBefore = await store.ExpireEligiblePayloadAsync(
            messageId, GlobexScope, ExplicitTtl, new FixedTimeProvider(Now));

        Assert.Equal(RetentionExpiryStatus.Blocked, foreignBefore.Status);
        Assert.Equal(RetentionExpiryBlockReason.ScopeMismatch, foreignBefore.Reason);
        Assert.True(await store.HasEncryptedPayloadAsync(messageId, AcmeScope));

        RetentionExpiryResult ownerExpiry = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now));
        Assert.Equal(RetentionExpiryStatus.Expired, ownerExpiry.Status);

        RetentionExpiryResult foreignAfter = await store.ExpireEligiblePayloadAsync(
            messageId, GlobexScope, ExplicitTtl, new FixedTimeProvider(Now));

        Assert.Equal(RetentionExpiryStatus.Blocked, foreignAfter.Status);
        Assert.Equal(RetentionExpiryBlockReason.ScopeMismatch, foreignAfter.Reason);
        Assert.Empty(await store.GetAuditForMessageAsync(messageId, GlobexScope));
    }

    [Fact]
    public async Task Retention_Audit_Table_Is_Append_Only()
    {
        DateTimeOffset renderedAt = Now.AddDays(-10);
        DateTimeOffset terminalAt = Now.AddDays(-9);
        Guid messageId = await SeedMessageWithRecipientsAsync(
            AcmeScope,
            renderedAt,
            new[] { (OutboxState.Sent, (DateTimeOffset?)terminalAt, (Guid?)null) });

        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);
        RetentionExpiryResult result = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now));

        Assert.Equal(RetentionExpiryStatus.Expired, result.Status);
        Guid auditId = result.Audit!.Id;

        await _fixture.AssertSqlStateAsync(
            () => _fixture.ExecuteAsync($"UPDATE mailer_retention_audit SET reason = 'tampered' WHERE id = '{auditId}';"),
            "23001");
        await _fixture.AssertSqlStateAsync(
            () => _fixture.ExecuteAsync($"DELETE FROM mailer_retention_audit WHERE id = '{auditId}';"),
            "23001");
    }

    [Theory]
    [InlineData(OutboxState.Sent, DeliveryEventType.Queued)]
    [InlineData(OutboxState.Sent, DeliveryEventType.Leased)]
    [InlineData(OutboxState.Sent, DeliveryEventType.NotAcceptedTransient)]
    [InlineData(OutboxState.Sent, DeliveryEventType.Unknown)]
    [InlineData(OutboxState.Sent, DeliveryEventType.Delay)]
    [InlineData(OutboxState.Failed, DeliveryEventType.Queued)]
    [InlineData(OutboxState.Failed, DeliveryEventType.NotAcceptedTransient)]
    [InlineData(OutboxState.Failed, DeliveryEventType.Unknown)]
    public async Task Nonterminal_Event_Alone_Cannot_Settle_Recipient_Even_When_Outbox_Appears_Terminal(
        OutboxState outboxState,
        DeliveryEventType nonterminalEventType)
    {
        DateTimeOffset renderedAt = Now.AddDays(-10);
        DateTimeOffset eventAt = Now.AddDays(-9);
        Guid messageId = await SeedMessageWithEventsAsync(
            AcmeScope,
            renderedAt,
            outboxState,
            new[] { (nonterminalEventType, eventAt, false) });

        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);

        RetentionExpiryResult result = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now));

        Assert.Equal(RetentionExpiryStatus.Blocked, result.Status);
        Assert.Equal(RetentionExpiryBlockReason.InsufficientTimestampEvidence, result.Reason);
        Assert.True(await store.HasEncryptedPayloadAsync(messageId, AcmeScope));
        Assert.Equal(0L, await CountAsync("mailer_retention_audit", messageId));
    }

    [Theory]
    [InlineData(OutboxState.Sent, DeliveryEventType.AcceptedByTransport)]
    [InlineData(OutboxState.Failed, DeliveryEventType.NotAcceptedPermanent)]
    [InlineData(OutboxState.Failed, DeliveryEventType.PolicyBlocked)]
    public async Task Quarantined_Terminal_Event_Alone_Cannot_Settle_Recipient(
        OutboxState outboxState,
        DeliveryEventType terminalEventType)
    {
        DateTimeOffset renderedAt = Now.AddDays(-10);
        DateTimeOffset eventAt = Now.AddDays(-9);
        Guid messageId = await SeedMessageWithEventsAsync(
            AcmeScope,
            renderedAt,
            outboxState,
            new[] { (terminalEventType, eventAt, true) });

        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);

        RetentionExpiryResult result = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now));

        Assert.Equal(RetentionExpiryStatus.Blocked, result.Status);
        Assert.Equal(RetentionExpiryBlockReason.InsufficientTimestampEvidence, result.Reason);
        Assert.True(await store.HasEncryptedPayloadAsync(messageId, AcmeScope));
        Assert.Equal(0L, await CountAsync("mailer_retention_audit", messageId));
    }

    [Theory]
    [InlineData(OutboxState.Sent, DeliveryEventType.NotAcceptedPermanent)]
    [InlineData(OutboxState.Sent, DeliveryEventType.PolicyBlocked)]
    [InlineData(OutboxState.Sent, DeliveryEventType.RemoteAccepted)]
    [InlineData(OutboxState.Sent, DeliveryEventType.Bounce)]
    [InlineData(OutboxState.Sent, DeliveryEventType.Complaint)]
    [InlineData(OutboxState.Failed, DeliveryEventType.AcceptedByTransport)]
    [InlineData(OutboxState.Failed, DeliveryEventType.Bounce)]
    public async Task Mismatched_Or_Remote_Event_Alone_Cannot_Settle_Recipient(
        OutboxState outboxState,
        DeliveryEventType eventType)
    {
        DateTimeOffset renderedAt = Now.AddDays(-10);
        DateTimeOffset eventAt = Now.AddDays(-9);
        Guid messageId = await SeedMessageWithEventsAsync(
            AcmeScope,
            renderedAt,
            outboxState,
            new[] { (eventType, eventAt, false) });

        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);

        RetentionExpiryResult result = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now));

        Assert.Equal(RetentionExpiryStatus.Blocked, result.Status);
        Assert.Equal(RetentionExpiryBlockReason.InsufficientTimestampEvidence, result.Reason);
        Assert.True(await store.HasEncryptedPayloadAsync(messageId, AcmeScope));
        Assert.Equal(0L, await CountAsync("mailer_retention_audit", messageId));
    }

    [Theory]
    [InlineData(OutboxState.Sent, DeliveryEventType.AcceptedByTransport)]
    [InlineData(OutboxState.Failed, DeliveryEventType.NotAcceptedPermanent)]
    [InlineData(OutboxState.Failed, DeliveryEventType.PolicyBlocked)]
    public async Task Matching_Terminal_Event_Expires_Once_With_Redacted_Audit_Even_With_Quarantined_And_Nonterminal_Events(
        OutboxState outboxState,
        DeliveryEventType terminalEventType)
    {
        DateTimeOffset renderedAt = Now.AddDays(-10);
        DateTimeOffset queuedAt = Now.AddDays(-9);
        DateTimeOffset terminalAt = Now.AddDays(-8);
        DateTimeOffset quarantinedAt = Now.AddDays(-1);
        Guid messageId = await SeedMessageWithEventsAsync(
            AcmeScope,
            renderedAt,
            outboxState,
            new[]
            {
                (DeliveryEventType.Queued, queuedAt, false),
                (terminalEventType, terminalAt, false),
                (terminalEventType, quarantinedAt, true)
            });

        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);

        RetentionExpiryResult first = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now));
        RetentionExpiryResult replay = await store.ExpireEligiblePayloadAsync(
            messageId, AcmeScope, ExplicitTtl, new FixedTimeProvider(Now.AddMinutes(1)));

        Assert.Equal(RetentionExpiryStatus.Expired, first.Status);
        Assert.Equal(terminalAt, first.AnchorTimestamp);
        Assert.NotNull(first.Audit);
        Assert.DoesNotContain("synthetic-secret-body", first.Audit!.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fixture.invalid", first.Audit.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(RetentionExpiryStatus.AlreadyExpired, replay.Status);
        Assert.Equal(first.Audit.Id, replay.Audit!.Id);
        Assert.False(await store.HasEncryptedPayloadAsync(messageId, AcmeScope));
        Assert.Equal(1L, await CountAsync("mailer_retention_audit", messageId));
    }

    private async Task<Guid> SeedMessageWithRecipientsAsync(
        Scope scope,
        DateTimeOffset renderedAt,
        IReadOnlyList<(OutboxState State, DateTimeOffset? TerminalAt, Guid? LeaseId)> recipients,
        bool isHeld = false,
        string? holdReason = null,
        bool includeIdempotency = false,
        bool includeSuppression = false)
    {
        Guid messageId = Guid.NewGuid();
        string contentHash = new string('a', 64);
        DateTimeOffset expiresAt = renderedAt.AddMinutes(15);

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        await using (var msgCmd = new NpgsqlCommand(
            """
            INSERT INTO mailer_messages (
                id, tenant_id, app_id, stream_id, template_id, template_version,
                content_hash, variables, expires_at, created_at)
            VALUES (
                @id, @tenant_id, @app_id, @stream_id, 'tmpl_transactional', 1,
                @content_hash, '{"name":"fixture"}', @expires_at, @created_at);
            """,
            conn))
        {
            msgCmd.Parameters.AddWithValue("@id", messageId);
            msgCmd.Parameters.AddWithValue("@tenant_id", scope.Tenant.Value);
            msgCmd.Parameters.AddWithValue("@app_id", scope.App.Value);
            msgCmd.Parameters.AddWithValue("@stream_id", scope.Stream.Value);
            msgCmd.Parameters.AddWithValue("@content_hash", contentHash);
            msgCmd.Parameters.AddWithValue("@expires_at", expiresAt);
            msgCmd.Parameters.AddWithValue("@created_at", renderedAt);
            await msgCmd.ExecuteNonQueryAsync();
        }

        for (int i = 0; i < recipients.Count; i++)
        {
            Guid recipientId = Guid.NewGuid();
            (OutboxState state, DateTimeOffset? terminalAt, Guid? leaseId) = recipients[i];
            string address = $"rcpt{i}@fixture.invalid";

            await using (var rcptCmd = new NpgsqlCommand(
                """
                INSERT INTO mailer_recipients (id, message_id, sequence, address, created_at)
                VALUES (@id, @message_id, @seq, @address, @created_at);
                """,
                conn))
            {
                rcptCmd.Parameters.AddWithValue("@id", recipientId);
                rcptCmd.Parameters.AddWithValue("@message_id", messageId);
                rcptCmd.Parameters.AddWithValue("@seq", i);
                rcptCmd.Parameters.AddWithValue("@address", address);
                rcptCmd.Parameters.AddWithValue("@created_at", renderedAt);
                await rcptCmd.ExecuteNonQueryAsync();
            }

            await using (var outboxCmd = new NpgsqlCommand(
                """
                INSERT INTO mailer_outbox (
                    id, message_id, recipient_id, sequence, available_at, created_at, state, lease_id, lease_owner)
                VALUES (
                    @id, @message_id, @recipient_id, @seq, @available_at, @created_at, @state, @lease_id, @lease_owner);
                """,
                conn))
            {
                outboxCmd.Parameters.AddWithValue("@id", Guid.NewGuid());
                outboxCmd.Parameters.AddWithValue("@message_id", messageId);
                outboxCmd.Parameters.AddWithValue("@recipient_id", recipientId);
                outboxCmd.Parameters.AddWithValue("@seq", i);
                outboxCmd.Parameters.AddWithValue("@available_at", renderedAt);
                outboxCmd.Parameters.AddWithValue("@created_at", renderedAt);
                outboxCmd.Parameters.AddWithValue("@state", (int)state);
                outboxCmd.Parameters.AddWithValue("@lease_id", (object?)leaseId ?? DBNull.Value);
                outboxCmd.Parameters.AddWithValue("@lease_owner", leaseId is null ? DBNull.Value : "worker-fixture-1");
                await outboxCmd.ExecuteNonQueryAsync();
            }

            if (terminalAt is DateTimeOffset occurredAt)
            {
                DeliveryEventType eventType = state == OutboxState.Failed
                    ? DeliveryEventType.NotAcceptedPermanent
                    : DeliveryEventType.AcceptedByTransport;
                await InsertDeliveryEventAsync(
                    conn,
                    scope,
                    messageId,
                    recipientId,
                    eventType,
                    occurredAt,
                    quarantined: false);
            }
        }

        if (includeIdempotency)
        {
            await using var idemCmd = new NpgsqlCommand(
                """
                INSERT INTO mailer_idempotency (
                    id, tenant_id, app_id, stream_id, idempotency_key, message_id,
                    content_hash, expires_at, created_at)
                VALUES (
                    @id, @tenant_id, @app_id, @stream_id, @key, @message_id,
                    @content_hash, @expires_at, @created_at);
                """,
                conn);
            idemCmd.Parameters.AddWithValue("@id", Guid.NewGuid());
            idemCmd.Parameters.AddWithValue("@tenant_id", scope.Tenant.Value);
            idemCmd.Parameters.AddWithValue("@app_id", scope.App.Value);
            idemCmd.Parameters.AddWithValue("@stream_id", scope.Stream.Value);
            idemCmd.Parameters.AddWithValue("@key", $"idem-{messageId:N}");
            idemCmd.Parameters.AddWithValue("@message_id", messageId);
            idemCmd.Parameters.AddWithValue("@content_hash", contentHash);
            idemCmd.Parameters.AddWithValue("@expires_at", renderedAt.AddHours(24));
            idemCmd.Parameters.AddWithValue("@created_at", renderedAt);
            await idemCmd.ExecuteNonQueryAsync();
        }

        if (includeSuppression)
        {
            await using var suppCmd = new NpgsqlCommand(
                """
                INSERT INTO mailer_suppressions (
                    id, scope_kind, tenant_id, app_id, stream_id, recipient, reason,
                    source_namespace, source_event_id, created_at)
                VALUES (
                    @id, 'stream', @tenant_id, @app_id, @stream_id, 'suppressed@fixture.invalid', 'complaint',
                    'fixture.feedback', @source_event_id, @created_at);
                """,
                conn);
            suppCmd.Parameters.AddWithValue("@id", Guid.NewGuid());
            suppCmd.Parameters.AddWithValue("@tenant_id", scope.Tenant.Value);
            suppCmd.Parameters.AddWithValue("@app_id", scope.App.Value);
            suppCmd.Parameters.AddWithValue("@stream_id", scope.Stream.Value);
            suppCmd.Parameters.AddWithValue("@source_event_id", $"supp-{messageId:N}");
            suppCmd.Parameters.AddWithValue("@created_at", renderedAt);
            await suppCmd.ExecuteNonQueryAsync();
        }

        await using var context = _fixture.CreateContext();
        var store = new RetentionStore(context);
        await store.StoreEncryptedPayloadAsync(
            messageId,
            scope,
            Encoding.UTF8.GetBytes("enc:v1:synthetic-secret-body-payload"),
            "kms-key-local-1",
            renderedAt,
            isHeld,
            holdReason);

        return messageId;
    }

    private async Task<Guid> SeedMessageWithEventsAsync(
        Scope scope,
        DateTimeOffset renderedAt,
        OutboxState outboxState,
        IReadOnlyList<(DeliveryEventType EventType, DateTimeOffset OccurredAt, bool Quarantined)> events)
    {
        Guid messageId = await SeedMessageWithRecipientsAsync(
            scope,
            renderedAt,
            new[] { (outboxState, (DateTimeOffset?)null, (Guid?)null) });

        Guid recipientId = await _fixture.ScalarAsync<Guid>(
            $"SELECT id FROM mailer_recipients WHERE message_id = '{messageId}' LIMIT 1;");

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        foreach ((DeliveryEventType eventType, DateTimeOffset occurredAt, bool quarantined) in events)
        {
            await InsertDeliveryEventAsync(
                conn,
                scope,
                messageId,
                recipientId,
                eventType,
                occurredAt,
                quarantined);
        }

        return messageId;
    }

    private static async Task InsertDeliveryEventAsync(
        NpgsqlConnection conn,
        Scope scope,
        Guid messageId,
        Guid recipientId,
        DeliveryEventType eventType,
        DateTimeOffset occurredAt,
        bool quarantined)
    {
        int provenanceClass = eventType is DeliveryEventType.RemoteAccepted
            or DeliveryEventType.Delay
            or DeliveryEventType.Bounce
            or DeliveryEventType.Complaint
            ? (int)DeliveryProvenanceClass.TransportRemote
            : (int)DeliveryProvenanceClass.ServerObserved;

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
                @provenance_class, 'fixture.dispatch', @source_event_id, @quarantined,
                @quarantine_reason, NULL, @created_at);
            """,
            conn);
        evtCmd.Parameters.AddWithValue("@id", Guid.NewGuid());
        evtCmd.Parameters.AddWithValue("@event_id", $"evt-{Guid.NewGuid():N}");
        evtCmd.Parameters.AddWithValue("@tenant_id", scope.Tenant.Value);
        evtCmd.Parameters.AddWithValue("@message_id", messageId);
        evtCmd.Parameters.AddWithValue("@recipient_id", recipientId);
        evtCmd.Parameters.AddWithValue("@attempt_id", quarantined ? DBNull.Value : Guid.NewGuid());
        evtCmd.Parameters.AddWithValue("@event_type", (int)eventType);
        evtCmd.Parameters.AddWithValue("@occurred_at", occurredAt);
        evtCmd.Parameters.AddWithValue("@observed_at", occurredAt);
        evtCmd.Parameters.AddWithValue("@provenance_class", provenanceClass);
        evtCmd.Parameters.AddWithValue("@source_event_id", $"src-{Guid.NewGuid():N}");
        evtCmd.Parameters.AddWithValue("@quarantined", quarantined);
        evtCmd.Parameters.AddWithValue("@quarantine_reason", quarantined ? DeliveryQuarantineReasons.UnmatchedCorrelation : DBNull.Value);
        evtCmd.Parameters.AddWithValue("@created_at", occurredAt);
        await evtCmd.ExecuteNonQueryAsync();
    }

    private Task<bool> TableExistsAsync(string tableName) =>
        _fixture.ScalarAsync<bool>(
            $"SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{tableName}');");

    private Task<bool> ColumnExistsAsync(string tableName, string columnName) =>
        _fixture.ScalarAsync<bool>(
            $"SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = '{tableName}' AND column_name = '{columnName}');");

    private Task<long> CountAsync(string tableName, Guid messageId) =>
        _fixture.ScalarAsync<long>($"SELECT count(*) FROM {tableName} WHERE message_id = '{messageId}';");

    private Task<long> CountMessagesAsync(Guid messageId) =>
        _fixture.ScalarAsync<long>($"SELECT count(*) FROM mailer_messages WHERE id = '{messageId}';");
}
