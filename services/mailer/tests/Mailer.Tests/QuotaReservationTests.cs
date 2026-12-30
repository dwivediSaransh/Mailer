using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Mailer.Domain.Usage;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the quota ledger in migration 004: a guarded increment never exceeds the
/// limit, a scoped dedupe key consumes once, concurrent reservations serialise on the counter row
/// so exactly the cap is granted, an injected failure rolls the reservation and counter back with
/// no dispatch row, and malformed arguments are rejected before any write. Runs on the shared
/// disposable PostgreSQL test instance; no live mail.
/// </summary>
public sealed class QuotaReservationTests : IClassFixture<QuotaFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);

    private readonly QuotaFixture _fixture;

    public QuotaReservationTests(QuotaFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Reserve_Within_Limit_Grants_And_Accumulates_Units()
    {
        var scope = CreateScope();

        var first = await new QuotaReservationStore(_fixture.CreateContext()).ReserveAsync(
            scope, "monthly-001", 2, 5, Now);
        var second = await new QuotaReservationStore(_fixture.CreateContext()).ReserveAsync(
            scope, "monthly-002", 3, 5, Now);

        Assert.True(first.IsGranted);
        Assert.Equal(2, first.ReservedUnits);
        Assert.Equal(2, first.UsedUnits);
        Assert.Equal(5, first.QuotaLimit);
        Assert.True(second.IsGranted);
        Assert.Equal(5, second.UsedUnits);

        Assert.Equal(2, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(5, await UsedAsync(scope));
        Assert.Equal(1, await CountAsync("mailer_quota_counters"));
    }

    [Fact]
    public async Task Reserve_Past_Limit_Is_Denied_And_Writes_Nothing_Outbox_Included()
    {
        var scope = CreateScope();
        var store = new QuotaReservationStore(_fixture.CreateContext());

        var granted = await store.ReserveAsync(scope, "cap-fill", 4, 5, Now);
        Assert.True(granted.IsGranted);

        var denied = await store.ReserveAsync(scope, "cap-over", 2, 5, Now);

        Assert.True(denied.IsDenied);
        Assert.Equal(Guid.Empty, denied.ReservationId);
        Assert.Equal(0, denied.ReservedUnits);
        Assert.Equal(4, denied.UsedUnits);
        Assert.Equal(5, denied.QuotaLimit);

        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(4, await UsedAsync(scope));
        Assert.Equal(0, await CountAsync("mailer_quota_reservations WHERE reservation_key = 'cap-over'"));
        // The denial path never reaches dispatch: no outbox row exists for the scope.
        Assert.Equal(0, await CountAsync("mailer_outbox"));
        Assert.Equal(0, await CountAsync("mailer_messages"));
    }

    [Fact]
    public async Task First_Over_Limit_Request_Leaves_No_Counter_Or_Reservation()
    {
        var scope = CreateScope();
        await using var context = _fixture.CreateContext();
        var store = new QuotaReservationStore(context);

        var denied = await store.ReserveAsync(scope, "first-request", 6, 5, Now);

        Assert.True(denied.IsDenied);
        Assert.Equal(0, denied.UsedUnits);
        Assert.Equal(5, denied.QuotaLimit);
        Assert.Equal(0, await CountAsync("mailer_quota_counters"));
        Assert.Equal(0, await CountAsync("mailer_quota_reservations"));
        Assert.True((await store.ReserveAsync(scope, "first-request", 5, 5, Now)).IsGranted);
    }

    [Fact]
    public async Task Existing_Counter_Rejects_A_Different_Limit_Without_Writes()
    {
        var scope = CreateScope();
        await using var context = _fixture.CreateContext();
        var store = new QuotaReservationStore(context);
        await store.ReserveAsync(scope, "initial-limit", 2, 5, Now);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.ReserveAsync(scope, "changed-limit", 1, 6, Now));

        Assert.Equal(2, await UsedAsync(scope));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
        var granted = await store.ReserveAsync(scope, "changed-limit", 3, 5, Now);
        Assert.True(granted.IsGranted);
        Assert.Equal(5, granted.UsedUnits);
    }

    [Fact]
    public async Task Denies_Increment_At_Integer_Limit_Without_Overflow()
    {
        var scope = CreateScope();
        await using var context = _fixture.CreateContext();
        var store = new QuotaReservationStore(context);
        await store.ReserveAsync(scope, "fill-limit", int.MaxValue, int.MaxValue, Now);

        var denied = await store.ReserveAsync(scope, "overflow", 1, int.MaxValue, Now);

        Assert.True(denied.IsDenied);
        Assert.Equal(int.MaxValue, denied.UsedUnits);
        Assert.Equal(int.MaxValue, await UsedAsync(scope));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
    }

    [Fact]
    public async Task Same_Key_Is_Deduplicated_And_Consumes_Once()
    {
        var scope = CreateScope();
        var store = new QuotaReservationStore(_fixture.CreateContext());

        var first = await store.ReserveAsync(scope, "retry-once", 2, 5, Now);
        var retry = await store.ReserveAsync(scope, "retry-once", 2, 5, Now);

        Assert.True(first.IsGranted);
        Assert.True(retry.IsDuplicate);
        Assert.Equal(first.ReservationId, retry.ReservationId);
        Assert.Equal(2, retry.ReservedUnits);
        Assert.Equal(2, retry.UsedUnits);
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(2, await UsedAsync(scope));
    }

    [Fact]
    public async Task Concurrent_Reservations_Never_Exceed_Limit()
    {
        const int limit = 10;
        const int attempts = 20;
        var scope = CreateScope();

        var results = await Task.WhenAll(Enumerable.Range(0, attempts).Select(async index =>
        {
            await using var context = _fixture.CreateContext();
            var store = new QuotaReservationStore(context);
            return await store.ReserveAsync(scope, $"race-{index}", 1, limit, Now);
        }));

        Assert.Equal(limit, results.Count(result => result.IsGranted));
        Assert.Equal(attempts - limit, results.Count(result => result.IsDenied));
        Assert.Equal(limit, await UsedAsync(scope));
        Assert.Equal(limit, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(
            limit,
            results.Where(result => result.IsGranted).Sum(result => result.ReservedUnits));
        Assert.All(results.Where(result => result.IsGranted), result => Assert.Equal(limit, result.QuotaLimit));
    }

    [Fact]
    public async Task Rollback_On_Injected_Failure_Restores_Counter_And_Writes_No_Reservation_Or_Outbox()
    {
        var scope = CreateScope();

        await _fixture.ExecuteAsync("""
            CREATE OR REPLACE FUNCTION mailer_test_fail_quota() RETURNS trigger
            LANGUAGE plpgsql AS $$
            BEGIN
              RAISE EXCEPTION 'injected quota failure' USING ERRCODE = 'P0001';
            END;
            $$;
            CREATE TRIGGER mailer_test_fail_quota_trg BEFORE INSERT ON mailer_quota_reservations
            FOR EACH ROW EXECUTE FUNCTION mailer_test_fail_quota();
            """);

        try
        {
            var store = new QuotaReservationStore(_fixture.CreateContext());

            await Assert.ThrowsAsync<PostgresException>(
                async () => await store.ReserveAsync(scope, "rollback-key", 3, 5, Now));

            Assert.Equal(0, await UsedAsync(scope));
            Assert.Equal(0, await CountAsync("mailer_quota_reservations"));
            Assert.Equal(0, await CountAsync("mailer_outbox"));
            Assert.Equal(0, await CountAsync("mailer_messages"));
        }
        finally
        {
            await _fixture.ExecuteAsync("DROP TRIGGER IF EXISTS mailer_test_fail_quota_trg ON mailer_quota_reservations");
            await _fixture.ExecuteAsync("DROP FUNCTION IF EXISTS mailer_test_fail_quota()");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Rejects_NonPositive_Units(int units)
    {
        var scope = CreateScope();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await new QuotaReservationStore(
                new MailerDbContext(new DbContextOptionsBuilder<MailerDbContext>().Options)).ReserveAsync(
                scope, "key", units, 5, Now));
    }

    [Fact]
    public async Task Rejects_NonPositive_Limit_And_Malformed_Keys()
    {
        var scope = CreateScope();
        var store = new QuotaReservationStore(
            new MailerDbContext(new DbContextOptionsBuilder<MailerDbContext>().Options));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await store.ReserveAsync(scope, "key", 1, 0, Now));
        await Assert.ThrowsAsync<ArgumentException>(async () => await store.ReserveAsync(scope, "", 1, 5, Now));
        await Assert.ThrowsAsync<ArgumentException>(async () => await store.ReserveAsync(scope, " bad key ", 1, 5, Now));
        await Assert.ThrowsAsync<ArgumentException>(async () => await store.ReserveAsync(scope, new string('x', 256), 1, 5, Now));
    }

    private Scope CreateScope() =>
        Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));

    private async Task<long> CountAsync(string where) => await _fixture.ScalarAsync<long>($"SELECT count(*) FROM {where}");

    private async Task<int> UsedAsync(Scope scope) =>
        await _fixture.ScalarAsync<int>(
            $"SELECT used_units FROM mailer_quota_counters WHERE tenant_id = '{scope.Tenant.Value}' AND app_id = '{scope.App.Value}' AND stream_id = '{scope.Stream.Value}'");
}

/// <summary>
/// Disposable PostgreSQL fixture applying the tenant baseline plus migrations 001-004, seeded with
/// the same baseline rows the intake tests use. Creates and drops one database per test class; it
/// never creates a container and never touches a live server.
/// </summary>
public sealed class QuotaFixture : IAsyncLifetime
{
    private const string DatabasePrefix = "mailer_quota_";

    private PostgresFixture? _postgres;

    private string _database = string.Empty;

    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        _postgres = await PostgresFixture.StartAsync();
        _database = $"{DatabasePrefix}{Guid.NewGuid():N}";
        ConnectionString = new NpgsqlConnectionStringBuilder(_postgres.ConnectionString)
        {
            Database = _database
        }.ConnectionString;

        await ExecuteAdminAsync($"CREATE DATABASE \"{_database}\";");
        await ExecuteAsync(ReadMigration("001_tenancy.sql"));
        await ExecuteAsync(ReadMigration("002_credentials.sql"));
        await ExecuteAsync(ReadMigration("003_intake.sql"));
        await ExecuteAsync(ReadMigration("004_quota.sql"));
        await SeedBaselineAsync();
    }

    public async Task ResetAsync()
    {
        await ExecuteAsync(
            "TRUNCATE mailer_quota_reservations, mailer_quota_counters, mailer_idempotency, " +
            "mailer_outbox, mailer_recipients, mailer_messages, mailer_sender_identities, " +
            "mailer_streams, mailer_applications, mailer_tenants CASCADE;");
        await SeedBaselineAsync();
    }

    public MailerDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<MailerDbContext>()
            .UseNpgsql(ConnectionString)
            .Options);

    public async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is T typed ? typed : default;
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task ExecuteAdminAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(ConnectionString) { Database = "postgres" }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        if (_postgres is null)
        {
            return;
        }

        try
        {
            await ExecuteAdminAsync($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)");
        }
        catch (PostgresException)
        {
            // The disposable database may already be gone; cleanup must not mask a result.
        }

        await _postgres.DisposeAsync();
    }

    private async Task SeedBaselineAsync()
    {
        await ExecuteAsync("""
            INSERT INTO mailer_tenants (tenant_id, created_at) VALUES ('acme', now()), ('globex', now());
            INSERT INTO mailer_applications (tenant_id, app_id, created_at)
                VALUES ('acme', 'billing', now()), ('globex', 'billing', now());
            INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) VALUES
                ('acme', 'billing', 'transactional', now()),
                ('globex', 'billing', 'transactional', now()),
                ('globex', 'billing', 'reports', now());
            INSERT INTO mailer_sender_identities
                (id, tenant_id, app_id, stream_id, verification_status, verification_method, created_at)
            VALUES ('11111111-1111-1111-1111-111111111111', 'acme', 'billing', 'transactional', 1, 'dkim', now());
            """);
    }

    private string ReadMigration(string fileName) =>
        File.ReadAllText(Path.Combine(FindMigrationsDirectory(), fileName));

    private static string FindMigrationsDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(
                directory.FullName,
                "services/mailer/src/Mailer.Persistence.PostgreSql/Migrations");
            if (File.Exists(Path.Combine(candidate, "004_quota.sql")))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Could not locate the Mailer migrations above the test output.");
    }
}
