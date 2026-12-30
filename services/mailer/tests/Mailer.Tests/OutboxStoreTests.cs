using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the durable outbox claim and publish state: a claim is one atomic
/// conditional update that only ever takes a pending, due dispatch in the caller's tenant and
/// leases it with a deadline, two workers can never hold the same dispatch, a claimed row is
/// never re-claimed (including after its lease expired, which stays visible as a stale lease),
/// and a completion only writes while the row is still leased. Outcomes are typed: sent and
/// unknown are terminal, a proven failure can return to pending only at a caller-supplied retry
/// time, and duplicate or stale acknowledgements never overwrite a row. Runs on a disposable
/// PostgreSQL instance with the versioned 001+002+003 schema; no live mail and no transport.
/// </summary>
public sealed class OutboxStoreTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset CreatedAt = Now.AddMinutes(-10);

    private static readonly Scope BillingStream =
        Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));

    private const int PendingState = 0;
    private const int InProgressState = 1;
    private const int SentState = 2;
    private const int FailedState = 3;
    private const int UnknownState = 4;

    private readonly IntakeMigrationFixture _fixture;

    public OutboxStoreTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        await _fixture.ExecuteAsync(_fixture.ReadMigration("007_outbox_claim_fence.sql"));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ScopedClaimFiltersTenantApplicationAndStreamBeforeChoosingTheNextRow()
    {
        await _fixture.ExecuteAsync("""
            INSERT INTO mailer_applications (tenant_id, app_id, created_at) VALUES ('acme', 'marketing', now());
            INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at)
            VALUES ('acme', 'marketing', 'transactional', now()), ('acme', 'billing', 'alerts', now());
            """);
        var foreignTenant = await SeedAsync("globex", "billing", "transactional", Now.AddMinutes(-5));
        var foreignApp = await SeedAsync("acme", "marketing", "transactional", Now.AddMinutes(-4));
        var foreignStream = await SeedAsync("acme", "billing", "alerts", Now.AddMinutes(-3));
        var intended = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1), Now.AddMinutes(1));

        await using var context = _fixture.CreateContext();
        var store = new OutboxStore(context);
        var result = await store.ClaimScopedAsync(BillingStream, "worker-scoped", TimeSpan.FromSeconds(30), Now);
        var claim = Assert.IsType<OutboxClaim>(result.Claim);
        Assert.Equal(intended.DispatchIds[0], claim.DispatchId);
        Assert.Equal(Now.AddSeconds(30), claim.LeaseExpiresAt);
        foreach (var unchanged in new[] { foreignTenant.DispatchIds[0], foreignApp.DispatchIds[0],
            foreignStream.DispatchIds[0], intended.DispatchIds[1] })
        {
            Assert.Equal(PendingState, await StateAsync(unchanged));
        }

        var legacy = await store.ClaimAsync("acme", "worker-tenant", TimeSpan.FromSeconds(30), Now);
        Assert.Equal(foreignApp.DispatchIds[0], Assert.IsType<OutboxClaim>(legacy.Claim).DispatchId);
    }

    [Fact]
    public async Task ScopedClaimWithNoMatchOrDefaultScopeLeavesPendingRowsUntouched()
    {
        var pending = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));
        var missingStream = Scope.Create(BillingStream.Tenant, BillingStream.App, StreamId.Create("missing"));
        await using var context = _fixture.CreateContext();
        var store = new OutboxStore(context);
        var result = await store.ClaimScopedAsync(missingStream, "worker-scoped", TimeSpan.FromSeconds(30), Now);

        Assert.Equal(OutboxClaimStatus.NotAvailable, result.Status);
        Assert.Null(result.Claim);
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await store.ClaimScopedAsync(default, "worker-scoped", TimeSpan.FromSeconds(30), Now));
        Assert.Equal(PendingState, await StateAsync(pending.DispatchIds[0]));
        Assert.Equal(Now.AddMinutes(-1), await AvailableAtAsync(pending.DispatchIds[0]));
    }

    [Fact]
    public async Task ConcurrentScopedWorkersCannotLeaseTheSameDispatch()
    {
        var intended = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));
        var foreign = await SeedAsync("globex", "billing", "transactional", Now.AddMinutes(-2));
        await using var first = _fixture.CreateContext();
        await using var second = _fixture.CreateContext();
        var claims = await Task.WhenAll(
            new OutboxStore(first).ClaimScopedAsync(BillingStream, "scoped-first", TimeSpan.FromSeconds(30), Now),
            new OutboxStore(second).ClaimScopedAsync(BillingStream, "scoped-second", TimeSpan.FromSeconds(30), Now));

        var winner = Assert.Single(claims, result => result.IsClaimed);
        Assert.Equal(intended.DispatchIds[0], Assert.IsType<OutboxClaim>(winner.Claim).DispatchId);
        Assert.Equal(PendingState, await StateAsync(foreign.DispatchIds[0]));
        Assert.Equal(InProgressState, await StateAsync(intended.DispatchIds[0]));
    }

    [Fact]
    public async Task Claim_Takes_One_Due_Pending_Row_And_Leases_It_With_A_Deadline()
    {
        var seeded = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));

        var result = await ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), Now);

        Assert.True(result.IsClaimed);
        Assert.NotNull(result.Claim);
        Assert.Equal(seeded.DispatchIds[0], result.Claim!.DispatchId);
        Assert.Equal(seeded.MessageId, result.Claim.MessageId);
        Assert.Equal(seeded.RecipientIds[0], result.Claim.RecipientId);
        Assert.Equal(0, result.Claim.Sequence);
        Assert.Equal("worker-1", result.Claim.LeaseOwner);
        Assert.NotEqual(Guid.Empty, result.Claim.LeaseId);
        Assert.Equal(Now, result.Claim.ClaimedAt);
        Assert.Equal(Now.AddSeconds(30), result.Claim.LeaseExpiresAt);

        Assert.Equal(InProgressState, await StateAsync(seeded.DispatchIds[0]));
        Assert.Equal(Now.AddSeconds(30), await AvailableAtAsync(seeded.DispatchIds[0]));
    }

    [Fact]
    public async Task Claim_Selects_The_Earliest_Due_Dispatch_Then_Sequence_Then_Id()
    {
        var seeded = await SeedAsync(
            "acme",
            "billing",
            "transactional",
            Now.AddMinutes(5),
            Now.AddMinutes(-1),
            Now.AddMinutes(-1));

        var first = await ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), Now);
        Assert.True(first.IsClaimed);
        Assert.Equal(seeded.DispatchIds[1], first.Claim!.DispatchId);

        var second = await ClaimAsync("acme", "worker-2", TimeSpan.FromSeconds(30), Now);
        Assert.True(second.IsClaimed);
        Assert.Equal(seeded.DispatchIds[2], second.Claim!.DispatchId);

        // The later row is still pending: ordering did not skip it or steal a future row.
        Assert.Equal(PendingState, await StateAsync(seeded.DispatchIds[0]));
        Assert.Equal(Now.AddMinutes(5), await AvailableAtAsync(seeded.DispatchIds[0]));
    }

    [Fact]
    public async Task Claim_With_No_Due_Pending_Row_Returns_NotAvailable_And_Writes_Nothing()
    {
        var seeded = await SeedAsync("acme", "billing", "transactional", Now.AddHours(1));

        var result = await ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), Now);

        Assert.False(result.IsClaimed);
        Assert.Null(result.Claim);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.Equal(PendingState, await StateAsync(seeded.DispatchIds[0]));
        Assert.Equal(Now.AddHours(1), await AvailableAtAsync(seeded.DispatchIds[0]));
    }

    [Fact]
    public async Task Claim_Skips_Terminal_Rows_And_Only_Takes_Pending_Due_Rows()
    {
        var earliest = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-3));
        var middle = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-2));
        var latest = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));

        // The earliest dispatch is claimed and completed, so it must stop being claimable.
        var first = await ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), Now);
        Assert.True(first.IsClaimed);
        Assert.Equal(earliest.DispatchIds[0], first.Claim!.DispatchId);

        var completed = await CompleteAsync(
            new OutboxCompletionRequest
            {
                DispatchId = earliest.DispatchIds[0],
                LeaseId = first.Claim!.LeaseId,
                Outcome = OutboxOutcome.Sent
            },
            Now.AddSeconds(5));
        Assert.Equal(OutboxCompletionStatus.Recorded, completed.Status);

        // The second claim takes the next pending row, not the terminal one.
        var second = await ClaimAsync("acme", "worker-2", TimeSpan.FromSeconds(30), Now);
        Assert.True(second.IsClaimed);
        Assert.Equal(middle.DispatchIds[0], second.Claim!.DispatchId);

        // A claimed row is not handed out again either.
        var third = await ClaimAsync("acme", "worker-3", TimeSpan.FromSeconds(30), Now);
        Assert.True(third.IsClaimed);
        Assert.Equal(latest.DispatchIds[0], third.Claim!.DispatchId);

        Assert.Equal(SentState, await StateAsync(earliest.DispatchIds[0]));
        Assert.Equal(InProgressState, await StateAsync(middle.DispatchIds[0]));
        Assert.Equal(InProgressState, await StateAsync(latest.DispatchIds[0]));
    }

    [Fact]
    public async Task Concurrent_Claims_Only_One_Winner_And_Never_Share_A_Dispatch()
    {
        var seeded = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1), Now.AddHours(1));

        await using var firstContext = _fixture.CreateContext();
        await using var secondContext = _fixture.CreateContext();

        var results = await Task.WhenAll(
            new OutboxStore(firstContext).ClaimAsync("acme", "worker-a", TimeSpan.FromSeconds(30), Now),
            new OutboxStore(secondContext).ClaimAsync("acme", "worker-b", TimeSpan.FromSeconds(30), Now));

        var claimed = Assert.Single(results, result => result.IsClaimed);
        var unavailable = Assert.Single(results, result => result.Status == OutboxClaimStatus.NotAvailable);
        Assert.Equal(seeded.DispatchIds[0], claimed.Claim!.DispatchId);
        Assert.Null(unavailable.Claim);
        Assert.Equal(InProgressState, await StateAsync(seeded.DispatchIds[0]));
    }

    [Fact]
    public async Task Claim_Is_Scoped_To_Callers_Tenant()
    {
        var acme = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));
        var globex = await SeedAsync("globex", "billing", "transactional", Now.AddMinutes(-2));

        var acmeClaim = await ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), Now);
        Assert.True(acmeClaim.IsClaimed);
        Assert.Equal(acme.DispatchIds[0], acmeClaim.Claim!.DispatchId);

        var globexClaim = await ClaimAsync("globex", "worker-2", TimeSpan.FromSeconds(30), Now);
        Assert.True(globexClaim.IsClaimed);
        Assert.Equal(globex.DispatchIds[0], globexClaim.Claim!.DispatchId);

        // The acme row stays leased to worker-1 and is not handed out again by another scope.
        var again = await ClaimAsync("acme", "worker-3", TimeSpan.FromSeconds(30), Now);
        Assert.False(again.IsClaimed);
        Assert.Equal(InProgressState, await StateAsync(acme.DispatchIds[0]));
    }

    [Fact]
    public async Task A_Stale_Claim_Is_Visible_Per_Tenant_And_Is_Not_Requeued_Automatically()
    {
        var acme = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));
        var globex = await SeedAsync("globex", "billing", "transactional", Now.AddMinutes(-2));

        var acmeClaim = await ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), Now);
        Assert.True(acmeClaim.IsClaimed);
        var globexClaim = await ClaimAsync("globex", "worker-2", TimeSpan.FromSeconds(30), Now);
        Assert.True(globexClaim.IsClaimed);

        // Inside the lease the claim is live and scoped to its tenant.
        var live = Assert.Single(
            await new OutboxStore(_fixture.CreateContext()).GetActiveLeasesAsync("acme", Now.AddSeconds(10)));
        Assert.Equal(acme.DispatchIds[0], live.DispatchId);
        Assert.False(live.IsStale);

        // After the deadline the same claim is visible as stale, and still not re-claimable.
        var later = Now.AddMinutes(1);
        var stale = Assert.Single(
            await new OutboxStore(_fixture.CreateContext()).GetActiveLeasesAsync("acme", later));
        Assert.Equal(acme.DispatchIds[0], stale.DispatchId);
        Assert.Equal(Now.AddSeconds(30), stale.LeaseExpiresAt);
        Assert.True(stale.IsStale);

        // The other tenant only sees its own lease, never the acme dispatch.
        var otherTenant = Assert.Single(
            await new OutboxStore(_fixture.CreateContext()).GetActiveLeasesAsync("globex", later));
        Assert.Equal(globex.DispatchIds[0], otherTenant.DispatchId);

        var reclaimed = await ClaimAsync("acme", "worker-3", TimeSpan.FromSeconds(30), later);
        Assert.False(reclaimed.IsClaimed);
        Assert.Null(reclaimed.Claim);
        Assert.Equal(InProgressState, await StateAsync(acme.DispatchIds[0]));
    }

    [Fact]
    public async Task Complete_With_A_Valid_Lease_Records_Sent_And_A_Duplicate_Is_Already_Recorded()
    {
        var seeded = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));
        var claimed = await ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), Now);
        Assert.True(claimed.IsClaimed);

        var completion = new OutboxCompletionRequest
        {
            DispatchId = claimed.Claim!.DispatchId,
            LeaseId = claimed.Claim!.LeaseId,
            Outcome = OutboxOutcome.Sent
        };

        var first = await CompleteAsync(completion, Now.AddSeconds(5));
        Assert.Equal(OutboxCompletionStatus.Recorded, first.Status);
        Assert.Equal(SentState, await StateAsync(seeded.DispatchIds[0]));

        var duplicate = await CompleteAsync(completion, Now.AddSeconds(6));
        Assert.Equal(OutboxCompletionStatus.AlreadyRecorded, duplicate.Status);
        Assert.Equal(SentState, await StateAsync(seeded.DispatchIds[0]));
    }

    [Fact]
    public async Task Complete_After_The_Lease_Expired_Is_Fenced_Off_And_Keeps_The_Row_In_Progress()
    {
        var seeded = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));
        var claimed = await ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), Now);
        Assert.True(claimed.IsClaimed);

        var late = await CompleteAsync(
            new OutboxCompletionRequest
            {
                DispatchId = claimed.Claim!.DispatchId,
                LeaseId = claimed.Claim!.LeaseId,
                Outcome = OutboxOutcome.Sent
            },
            Now.AddMinutes(2));

        Assert.Equal(OutboxCompletionStatus.LeaseLost, late.Status);
        Assert.Equal(InProgressState, await StateAsync(seeded.DispatchIds[0]));

        var leases = await new OutboxStore(_fixture.CreateContext())
            .GetActiveLeasesAsync("acme", Now.AddMinutes(2));
        var lease = Assert.Single(leases);
        Assert.Equal(seeded.DispatchIds[0], lease.DispatchId);
        Assert.True(lease.IsStale);
    }

    [Fact]
    public async Task Failed_Without_Retry_Is_Final_And_Unknown_Is_Never_Requeued()
    {
        var failure = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-2));
        var ambiguity = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));

        var failureClaim = await ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), Now);
        Assert.True(failureClaim.IsClaimed);
        Assert.Equal(failure.DispatchIds[0], failureClaim.Claim!.DispatchId);

        var failureCompletion = await CompleteAsync(
            new OutboxCompletionRequest
            {
                DispatchId = failureClaim.Claim.DispatchId,
                LeaseId = failureClaim.Claim.LeaseId,
                Outcome = OutboxOutcome.Failed
            },
            Now.AddSeconds(5));
        Assert.Equal(OutboxCompletionStatus.Recorded, failureCompletion.Status);
        Assert.Equal(FailedState, await StateAsync(failure.DispatchIds[0]));

        var unknownClaim = await ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), Now);
        Assert.True(unknownClaim.IsClaimed);
        Assert.Equal(ambiguity.DispatchIds[0], unknownClaim.Claim!.DispatchId);

        var unknownCompletion = await CompleteAsync(
            new OutboxCompletionRequest
            {
                DispatchId = unknownClaim.Claim.DispatchId,
                LeaseId = unknownClaim.Claim.LeaseId,
                Outcome = OutboxOutcome.Unknown
            },
            Now.AddSeconds(6));
        Assert.Equal(OutboxCompletionStatus.Recorded, unknownCompletion.Status);
        Assert.Equal(UnknownState, await StateAsync(ambiguity.DispatchIds[0]));

        // Neither a final failure nor an unknown is claimable again, even late.
        var next = await ClaimAsync("acme", "worker-2", TimeSpan.FromSeconds(30), Now.AddHours(1));
        Assert.False(next.IsClaimed);
        Assert.Equal(FailedState, await StateAsync(failure.DispatchIds[0]));
        Assert.Equal(UnknownState, await StateAsync(ambiguity.DispatchIds[0]));
    }

    [Fact]
    public async Task Failed_With_A_Retry_Returns_To_Pending_At_The_Callers_Time_Only()
    {
        var seeded = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));
        var claimed = await ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), Now);
        Assert.True(claimed.IsClaimed);

        var retryAt = Now.AddMinutes(5);
        var completion = await CompleteAsync(
            new OutboxCompletionRequest
            {
                DispatchId = claimed.Claim!.DispatchId,
                LeaseId = claimed.Claim!.LeaseId,
                Outcome = OutboxOutcome.Failed,
                RetryAfter = retryAt
            },
            Now.AddSeconds(5));

        Assert.Equal(OutboxCompletionStatus.Recorded, completion.Status);
        Assert.Equal(PendingState, await StateAsync(seeded.DispatchIds[0]));
        Assert.Equal(retryAt, await AvailableAtAsync(seeded.DispatchIds[0]));

        // Not claimable before the retry time, claimable after it with a fresh lease.
        var before = await ClaimAsync("acme", "worker-2", TimeSpan.FromSeconds(30), Now.AddMinutes(4));
        Assert.False(before.IsClaimed);

        var after = await ClaimAsync("acme", "worker-2", TimeSpan.FromSeconds(30), retryAt.AddSeconds(1));
        Assert.True(after.IsClaimed);
        Assert.Equal(seeded.DispatchIds[0], after.Claim!.DispatchId);
        Assert.Equal(retryAt.AddSeconds(1).AddSeconds(30), after.Claim.LeaseExpiresAt);
        Assert.NotEqual(claimed.Claim!.LeaseId, after.Claim.LeaseId);
        var staleAck = await CompleteAsync(new OutboxCompletionRequest
        {
            DispatchId = after.Claim.DispatchId,
            LeaseId = claimed.Claim.LeaseId,
            Outcome = OutboxOutcome.Sent
        }, retryAt.AddSeconds(2));
        Assert.Equal(OutboxCompletionStatus.LeaseLost, staleAck.Status);
        Assert.Equal(InProgressState, await StateAsync(seeded.DispatchIds[0]));
        var validAck = await CompleteAsync(new OutboxCompletionRequest
        {
            DispatchId = after.Claim.DispatchId,
            LeaseId = after.Claim.LeaseId,
            Outcome = OutboxOutcome.Sent
        }, retryAt.AddSeconds(3));
        Assert.Equal(OutboxCompletionStatus.Recorded, validAck.Status);
    }

    [Fact]
    public async Task Migration_Is_Idempotent_And_Preexisting_Unfenced_Lease_Remains_Quarantined()
    {
        var seeded = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));
        var id = seeded.DispatchIds[0];
        // Simulate an outstanding pre-migration lease without a persisted claim token.
        await _fixture.ExecuteAsync($"UPDATE mailer_outbox SET state = 1, lease_id = NULL, lease_owner = NULL WHERE id = '{id}'");
        await _fixture.ExecuteAsync(_fixture.ReadMigration("007_outbox_claim_fence.sql"));
        await _fixture.ExecuteAsync(_fixture.ReadMigration("007_outbox_claim_fence.sql"));
        var late = await CompleteAsync(new OutboxCompletionRequest
        {
            DispatchId = id, LeaseId = Guid.NewGuid(), Outcome = OutboxOutcome.Sent
        }, Now);
        Assert.Equal(OutboxCompletionStatus.LeaseLost, late.Status);
        Assert.Equal(InProgressState, await StateAsync(id));
        Assert.False((await ClaimAsync("acme", "worker-new", TimeSpan.FromSeconds(30), Now.AddHours(1))).IsClaimed);
    }

    [Fact]
    public async Task A_Forged_Claim_Token_Cannot_Complete_The_Live_Lease()
    {
        var seeded = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));
        var claimed = await ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), Now);
        Assert.True(claimed.IsClaimed);
        var result = await CompleteAsync(new OutboxCompletionRequest
        {
            DispatchId = claimed.Claim!.DispatchId,
            LeaseId = Guid.NewGuid(),
            Outcome = OutboxOutcome.Sent
        }, Now.AddSeconds(1));
        Assert.Equal(OutboxCompletionStatus.LeaseLost, result.Status);
        Assert.Equal(InProgressState, await StateAsync(seeded.DispatchIds[0]));
    }

    [Fact]
    public async Task Invalid_Claim_Arguments_Throw_Before_Writing_Anything()
    {
        var seeded = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));
        await using var context = _fixture.CreateContext();
        var store = new OutboxStore(context);

        await Assert.ThrowsAsync<ArgumentException>(
            () => store.ClaimAsync("", "worker-1", TimeSpan.FromSeconds(30), Now));
        await Assert.ThrowsAsync<ArgumentException>(
            () => store.ClaimAsync("acme", "", TimeSpan.FromSeconds(30), Now));
        await Assert.ThrowsAsync<ArgumentException>(
            () => store.ClaimAsync("acme", "worker-1", TimeSpan.Zero, Now));
        await Assert.ThrowsAsync<ArgumentException>(
            () => store.ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), default));

        Assert.Equal(PendingState, await StateAsync(seeded.DispatchIds[0]));
        Assert.Equal(Now.AddMinutes(-1), await AvailableAtAsync(seeded.DispatchIds[0]));
    }

    [Fact]
    public async Task Invalid_Completion_Arguments_Throw_Before_Writing_Anything()
    {
        var seeded = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));
        var claimed = await ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), Now);
        Assert.True(claimed.IsClaimed);

        await using var context = _fixture.CreateContext();
        var store = new OutboxStore(context);

        await Assert.ThrowsAsync<ArgumentException>(
            () => store.CompleteAsync(
                new OutboxCompletionRequest { DispatchId = Guid.Empty, LeaseId = Guid.NewGuid(), Outcome = OutboxOutcome.Sent },
                Now));
        await Assert.ThrowsAsync<ArgumentException>(
            () => store.CompleteAsync(
                new OutboxCompletionRequest
                {
                    DispatchId = claimed.Claim!.DispatchId,
                    LeaseId = claimed.Claim!.LeaseId,
                    Outcome = OutboxOutcome.Sent,
                    RetryAfter = Now.AddMinutes(1)
                },
                Now));
        await Assert.ThrowsAsync<ArgumentException>(
            () => store.CompleteAsync(
                new OutboxCompletionRequest
                {
                    DispatchId = claimed.Claim!.DispatchId,
                    LeaseId = claimed.Claim!.LeaseId,
                    Outcome = OutboxOutcome.Failed,
                    RetryAfter = Now
                },
                Now));
        await Assert.ThrowsAsync<ArgumentException>(
            () => store.CompleteAsync(
                new OutboxCompletionRequest
                {
                    DispatchId = claimed.Claim!.DispatchId,
                    LeaseId = claimed.Claim!.LeaseId,
                    Outcome = OutboxOutcome.Sent
                },
                default));

        // Every rejection left the lease untouched.
        Assert.Equal(InProgressState, await StateAsync(seeded.DispatchIds[0]));
        Assert.Equal(Now.AddSeconds(30), await AvailableAtAsync(seeded.DispatchIds[0]));
    }

    [Fact]
    public async Task A_Completion_For_A_Dispatch_That_Does_Not_Exist_Is_Rejected_Without_Writing()
    {
        var result = await CompleteAsync(
            new OutboxCompletionRequest
            {
                DispatchId = Guid.NewGuid(),
                LeaseId = Guid.NewGuid(),
                Outcome = OutboxOutcome.Sent
            },
            Now);

        Assert.Equal(OutboxCompletionStatus.Rejected, result.Status);
        Assert.Equal(0, await CountAsync("mailer_outbox WHERE state = 1"));
    }

    [Fact]
    public async Task Claim_And_Complete_Write_Only_The_Outbox_Row()
    {
        var seeded = await SeedAsync("acme", "billing", "transactional", Now.AddMinutes(-1));
        var claimed = await ClaimAsync("acme", "worker-1", TimeSpan.FromSeconds(30), Now);
        Assert.True(claimed.IsClaimed);

        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(1, await CountAsync("mailer_recipients"));
        Assert.Equal(0, await CountAsync("mailer_idempotency"));

        var completion = await CompleteAsync(
            new OutboxCompletionRequest
            {
                DispatchId = claimed.Claim!.DispatchId,
                LeaseId = claimed.Claim!.LeaseId,
                Outcome = OutboxOutcome.Sent
            },
            Now.AddSeconds(5));
        Assert.Equal(OutboxCompletionStatus.Recorded, completion.Status);

        // Neither the claim nor the publish creates, updates or removes any other table's row:
        // the operations are confined to the outbox row inside their database transaction, and
        // the store holds no transport dependency that could do work on the wire.
        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(1, await CountAsync("mailer_recipients"));
        Assert.Equal(0, await CountAsync("mailer_idempotency"));
        Assert.Equal(SentState, await StateAsync(seeded.DispatchIds[0]));
    }

    private async Task<OutboxClaimResult> ClaimAsync(
        string tenantId,
        string leaseOwner,
        TimeSpan leaseDuration,
        DateTimeOffset now)
    {
        await using var context = _fixture.CreateContext();
        return await new OutboxStore(context).ClaimAsync(tenantId, leaseOwner, leaseDuration, now);
    }

    private async Task<OutboxCompletionResult> CompleteAsync(
        OutboxCompletionRequest request,
        DateTimeOffset now)
    {
        await using var context = _fixture.CreateContext();
        return await new OutboxStore(context).CompleteAsync(request, now);
    }

    /// <summary>
    /// Seeds one message with one pending dispatch per supplied availability time, all in the
    /// given tenant/stream. Rows are created in the same transaction so the composite foreign
    /// keys and the partial claim index are exercised exactly as the intake writes them.
    /// </summary>
    private async Task<SeededDispatch> SeedAsync(
        string tenant,
        string app,
        string stream,
        params DateTimeOffset[] availableAt)
    {
        var scope = Scope.Create(TenantId.Create(tenant), AppId.Create(app), StreamId.Create(stream));
        var sender = SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim");
        var recipients = availableAt
            .Select((_, index) => Recipient.Create($"user{index}@invalid.test", index, CreatedAt))
            .ToArray();

        var message = Message.Create(
            scope,
            sender,
            "welcome",
            1,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["template"] = "welcome" },
            recipients,
            CreatedAt.AddDays(1),
            CreatedAt);

        var dispatchIds = recipients.Select(_ => Guid.NewGuid()).ToArray();
        var rows = new List<object> { MessageMapping.CreateRow(message) };

        for (var index = 0; index < recipients.Length; index++)
        {
            rows.Add(MessageMapping.CreateRow(OutboxItem.Create(
                dispatchIds[index],
                message.Id,
                recipients[index].Id,
                index,
                availableAt[index],
                CreatedAt)));
        }

        await _fixture.SaveAsync(rows.ToArray());

        return new SeededDispatch(
            message.Id,
            dispatchIds,
            recipients.Select(recipient => recipient.Id).ToArray());
    }

    private async Task<int> StateAsync(Guid dispatchId) =>
        await _fixture.ScalarAsync<int>($"SELECT state FROM mailer_outbox WHERE id = '{dispatchId}'");

    private async Task<DateTimeOffset> AvailableAtAsync(Guid dispatchId)
    {
        var value = await _fixture.ScalarAsync<DateTime>(
            $"SELECT available_at FROM mailer_outbox WHERE id = '{dispatchId}'");

        return new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }

    private async Task<long> CountAsync(string where) =>
        await _fixture.ScalarAsync<long>($"SELECT count(*) FROM {where}");

    private sealed record SeededDispatch(
        Guid MessageId,
        IReadOnlyList<Guid> DispatchIds,
        IReadOnlyList<Guid> RecipientIds);
}
