using System;
using System.IO;
using System.Threading.Tasks;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// One disposable database with the versioned 001-005 schema applied, shared by the tests in the
/// class. Each test truncates only the lease table.
/// </summary>
public sealed class AttemptLeaseFixture : IAsyncLifetime
{
    private const string CreateFileName = "005_attempt_lease.sql";

    public PostgresFixture Fixture = null!;

    public string ConnectionString = "";

    private string _database = "";

    public async Task InitializeAsync()
    {
        Fixture = await PostgresFixture.StartAsync();
        _database = $"mailer_attempt_lease_{Guid.NewGuid():N}";
        ConnectionString = new NpgsqlConnectionStringBuilder(Fixture.ConnectionString)
        {
            Database = _database
        }.ConnectionString;

        await ExecuteAdminAsync($"CREATE DATABASE \"{_database}\";");
        await ExecuteAsync(ReadMigration("001_tenancy.sql"));
        await ExecuteAsync(ReadMigration("002_credentials.sql"));
        await ExecuteAsync(ReadMigration("003_intake.sql"));
        await ExecuteAsync(ReadMigration("004_quota.sql"));
        await ExecuteAsync(ReadMigration(CreateFileName));
    }

    public async Task DisposeAsync()
    {
        try
        {
            await ExecuteAdminAsync($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)");
        }
        catch (PostgresException)
        {
            // The disposable database may already be gone; cleanup must not mask a result.
        }

        await Fixture.DisposeAsync();
    }

    public async Task ResetAsync()
    {
        await ExecuteAsync("TRUNCATE mailer_attempt_leases;");
    }

    public MailerDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<MailerDbContext>()
            .UseNpgsql(ConnectionString)
            .Options);

    public async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<long> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is long typed ? typed : 0;
    }

    public async Task ExecuteAdminAsync(string sql) => await ExecuteAdminOnAsync(ConnectionString, sql);

    public static async Task ExecuteAdminOnAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public string ReadMigration(string fileName) =>
        File.ReadAllText(Path.Combine(FindMigrationsDirectory(), fileName));

    private static string FindMigrationsDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(
                directory.FullName,
                "services/mailer/src/Mailer.Persistence.PostgreSql/Migrations");
            if (File.Exists(Path.Combine(candidate, CreateFileName)))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException(
            $"Could not locate {CreateFileName} above the test output; run the tests from the Mailer checkout.");
    }

    /// <summary>Returns the current lease row through a short-lived context.</summary>
    public async Task<AttemptLease?> GetLeaseAsync(Guid attemptId)
    {
        await using var context = CreateContext();
        return await new AttemptLeaseStore(context).GetLeaseAsync(attemptId);
    }
}

/// <summary>
/// Focused coverage for the persisted attempt lease and monotonic fence token: competing workers
/// never hold the same attempt, a live lease is never re-claimed or renewed, the owner of an expired
/// lease is stale and cannot claim it anew, a different worker takes an expired lease over with a
/// higher fence, and a completion with a stale fence or an expired lease is fenced off while a
/// duplicate completion never rewrites a terminal row. Runs on a disposable PostgreSQL instance with
/// the versioned 001+002+003+004+005 schema; no live mail and no transport.
/// </summary>
public sealed class AttemptLeaseTests : IClassFixture<AttemptLeaseFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 5, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private readonly AttemptLeaseFixture _fixture;

    public AttemptLeaseTests(AttemptLeaseFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Competing_Workers_Hold_One_Lease_And_Takeover_Advance_The_Monotonic_Fence()
    {
        var attempt = Guid.NewGuid();
        var other = Guid.NewGuid();

        var first = await ClaimAsync(attempt, "worker-1", Now);
        Assert.True(first.IsClaimed);
        Assert.Equal(1, first.Lease!.Fence);
        Assert.Equal("worker-1", first.Lease.LeaseOwner);
        Assert.Equal(Now, first.Lease.ClaimedAt);
        Assert.Equal(Now + Lease, first.Lease.LeaseExpiresAt);
        Assert.False(first.Lease.IsTerminal);

        // A second worker cannot share the live lease, and the owner cannot renew it through a claim.
        var competitor = await ClaimAsync(attempt, "worker-2", Now);
        Assert.False(competitor.IsClaimed);
        Assert.Null(competitor.Lease);
        Assert.Equal("worker-1", (await _fixture.GetLeaseAsync(attempt))!.LeaseOwner);

        var renewal = await ClaimAsync(attempt, "worker-1", Now);
        Assert.False(renewal.IsClaimed);
        Assert.Equal(1, (await _fixture.GetLeaseAsync(attempt))!.Fence);

        // A lease is per attempt, so a different attempt is freely claimable.
        var otherClaim = await ClaimAsync(other, "worker-1", Now);
        Assert.True(otherClaim.IsClaimed);
        Assert.Equal(1, otherClaim.Lease!.Fence);

        // After expiry the stale owner cannot claim the attempt anew...
        var later = Now + TimeSpan.FromSeconds(31);
        var stale = await ClaimAsync(attempt, "worker-1", later);
        Assert.False(stale.IsClaimed);
        Assert.Contains("stale", stale.Reason, StringComparison.OrdinalIgnoreCase);
        var current = await _fixture.GetLeaseAsync(attempt);
        Assert.NotNull(current);
        Assert.Equal("worker-1", current!.LeaseOwner);
        Assert.Equal(1, current.Fence);

        // ...but a different worker takes it over with fence 2 and a fresh deadline.
        var takeover = await ClaimAsync(attempt, "worker-2", later);
        Assert.True(takeover.IsClaimed);
        Assert.Equal(2, takeover.Lease!.Fence);
        Assert.Equal("worker-2", takeover.Lease.LeaseOwner);
        Assert.Equal(later, takeover.Lease.ClaimedAt);
        Assert.Equal(later + Lease, takeover.Lease.LeaseExpiresAt);

        // A second takeover advances the fence again, never reuses it.
        var laterTwo = later + TimeSpan.FromSeconds(31);
        var secondTakeover = await ClaimAsync(attempt, "worker-3", laterTwo);
        Assert.True(secondTakeover.IsClaimed);
        Assert.Equal(3, secondTakeover.Lease!.Fence);

        // The stale fence from the first holder is fenced off, and the current owner can close it.
        var staleCompletion = await CompleteAsync(
            new AttemptCompletionRequest(attempt, AttemptCompletion.AcceptedByTransport, 1),
            laterTwo);
        Assert.Equal(AttemptCompletionStatus.LeaseLost, staleCompletion.Status);

        var recorded = await CompleteAsync(
            new AttemptCompletionRequest(attempt, AttemptCompletion.AcceptedByTransport, 3),
            laterTwo);
        Assert.Equal(AttemptCompletionStatus.Recorded, recorded.Status);

        // A terminal attempt is never leased again, even by a fresh worker after expiry.
        var terminal = await ClaimAsync(attempt, "worker-4", laterTwo + TimeSpan.FromMinutes(1));
        Assert.False(terminal.IsClaimed);
        Assert.Contains("terminal", terminal.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Concurrent_Claims_Only_One_Winner_And_Never_Share_A_Lease()
    {
        var attempt = Guid.NewGuid();

        await using var firstContext = _fixture.CreateContext();
        await using var secondContext = _fixture.CreateContext();

        var results = await Task.WhenAll(
            new AttemptLeaseStore(firstContext).ClaimAsync(attempt, "worker-a", Lease, Now),
            new AttemptLeaseStore(secondContext).ClaimAsync(attempt, "worker-b", Lease, Now));

        var claimed = Assert.Single(results, result => result.IsClaimed);
        var unavailable = Assert.Single(results, result => result.Status == AttemptLeaseStatus.NotAvailable);
        Assert.Null(unavailable.Lease);
        Assert.Equal(1, claimed.Lease!.Fence);
        Assert.Equal(1, await _fixture.ScalarAsync("SELECT count(*) FROM mailer_attempt_leases"));
        Assert.Equal(claimed.Lease!.LeaseOwner, (await _fixture.GetLeaseAsync(attempt))!.LeaseOwner);
    }

    [Fact]
    public async Task Complete_With_A_Stale_Fence_Is_Fenced_Off_And_A_Duplicate_Is_Already_Recorded()
    {
        var attempt = Guid.NewGuid();
        var claimed = await ClaimAsync(attempt, "worker-1", Now);
        Assert.True(claimed.IsClaimed);

        // A wrong fence is rejected even while the lease is live, and writes nothing.
        var wrongFence = await CompleteAsync(
            new AttemptCompletionRequest(attempt, AttemptCompletion.Failed, 999),
            Now.AddSeconds(5));
        Assert.Equal(AttemptCompletionStatus.LeaseLost, wrongFence.Status);
        var untouched = await _fixture.GetLeaseAsync(attempt);
        Assert.NotNull(untouched);
        Assert.Equal(1, untouched!.Fence);
        Assert.False(untouched.IsTerminal);

        // The owner can close it with its fence; the duplicate is discarded.
        var recorded = await CompleteAsync(
            new AttemptCompletionRequest(attempt, AttemptCompletion.Failed, 1),
            Now.AddSeconds(6));
        Assert.Equal(AttemptCompletionStatus.Recorded, recorded.Status);
        Assert.True((await _fixture.GetLeaseAsync(attempt))!.IsTerminal);

        var duplicate = await CompleteAsync(
            new AttemptCompletionRequest(attempt, AttemptCompletion.Unknown, 1),
            Now.AddSeconds(7));
        Assert.Equal(AttemptCompletionStatus.AlreadyRecorded, duplicate.Status);
        Assert.Equal(1, await _fixture.ScalarAsync(
            $"SELECT count(*) FROM mailer_attempt_leases WHERE attempt_id = '{attempt:D}' AND terminal_outcome = 1"));
    }

    [Fact]
    public async Task Completion_After_The_Lease_Expired_Is_Fenced_Off_And_The_Attempt_Remains_Takeable()
    {
        var attempt = Guid.NewGuid();
        var claimed = await ClaimAsync(attempt, "worker-1", Now);
        Assert.True(claimed.IsClaimed);

        var late = await CompleteAsync(
            new AttemptCompletionRequest(attempt, AttemptCompletion.AcceptedByTransport, 1),
            Now + Lease + TimeSpan.FromSeconds(1));
        Assert.Equal(AttemptCompletionStatus.LeaseLost, late.Status);

        var lease = await _fixture.GetLeaseAsync(attempt);
        Assert.NotNull(lease);
        Assert.False(lease!.IsTerminal);
        Assert.Equal(1, lease.Fence);

        // A different worker can take the expired lease over; the old fence still cannot complete it.
        var takeover = await ClaimAsync(attempt, "worker-2", Now + Lease + TimeSpan.FromSeconds(2));
        Assert.True(takeover.IsClaimed);
        Assert.Equal(2, takeover.Lease!.Fence);

        var stale = await CompleteAsync(
            new AttemptCompletionRequest(attempt, AttemptCompletion.AcceptedByTransport, 1),
            Now + Lease + TimeSpan.FromSeconds(3));
        Assert.Equal(AttemptCompletionStatus.LeaseLost, stale.Status);

        var recorded = await CompleteAsync(
            new AttemptCompletionRequest(attempt, AttemptCompletion.Unknown, 2),
            Now + Lease + TimeSpan.FromSeconds(3));
        Assert.Equal(AttemptCompletionStatus.Recorded, recorded.Status);
    }

    [Fact]
    public async Task Invalid_Claim_Arguments_Throw_Before_Writing_Anything()
    {
        var attempt = Guid.NewGuid();
        await using var context = _fixture.CreateContext();
        var store = new AttemptLeaseStore(context);

        await Assert.ThrowsAsync<ArgumentException>(() => store.ClaimAsync(Guid.Empty, "worker-1", Lease, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ClaimAsync(attempt, "", Lease, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ClaimAsync(attempt, "worker-1", TimeSpan.Zero, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ClaimAsync(attempt, "worker-1", Lease, default));

        Assert.Null(await store.GetLeaseAsync(attempt));
        Assert.Equal(0, await _fixture.ScalarAsync("SELECT count(*) FROM mailer_attempt_leases"));
    }

    private async Task<AttemptLeaseResult> ClaimAsync(Guid attemptId, string leaseOwner, DateTimeOffset now) =>
        await new AttemptLeaseStore(_fixture.CreateContext()).ClaimAsync(attemptId, leaseOwner, Lease, now);

    private async Task<AttemptCompletionResult> CompleteAsync(
        AttemptCompletionRequest request,
        DateTimeOffset now) =>
        await new AttemptLeaseStore(_fixture.CreateContext()).CompleteAsync(request, now);
}