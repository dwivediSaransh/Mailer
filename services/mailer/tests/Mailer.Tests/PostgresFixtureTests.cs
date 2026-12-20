using Mailer.Tests.Fixtures;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the disposable PostgreSQL fixture: schema application, transaction
/// rollback, SQL errors surfacing as PostgreSQL errors, and failing fast when the configured
/// connection is unreachable. No live mail is involved.
/// </summary>
public sealed class PostgresFixtureTests : IAsyncLifetime
{
    private PostgresFixture _fixture = null!;
    private SqlMigrationFixture _sql = null!;

    public async Task InitializeAsync()
    {
        _fixture = await PostgresFixture.StartAsync();
        _sql = new SqlMigrationFixture(_fixture.ConnectionString);
        await _sql.OpenAsync();
    }

    public async Task DisposeAsync()
    {
        await _sql.DisposeAsync();
        await _fixture.DisposeAsync();
    }

    [Fact]
    public async Task Applied_sql_creates_and_persists_a_table()
    {
        await _sql.ApplyAsync(
            """
            CREATE TABLE mlr_fixture_probe (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                note text NOT NULL
            );

            INSERT INTO mlr_fixture_probe (note) VALUES ('persisted');
            """);

        var count = await _sql.ScalarAsync<long>("SELECT count(*) FROM mlr_fixture_probe");
        var note = await _sql.ScalarAsync<string>("SELECT note FROM mlr_fixture_probe WHERE id = 1");

        Assert.Equal(1, count);
        Assert.Equal("persisted", note);
        var expectedDatabase = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString).Database;
        Assert.Equal(expectedDatabase, await _sql.ScalarAsync<string>("SELECT current_database()"));
    }

    [Fact]
    public async Task Rolled_back_transaction_leaves_no_rows()
    {
        await _sql.ApplyAsync(
            """
            CREATE TABLE mlr_fixture_rollback_probe (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                note text NOT NULL
            );
            """);

        await using var transaction = await _sql.BeginTransactionAsync();

        await using (var insert = new NpgsqlCommand(
            "INSERT INTO mlr_fixture_rollback_probe (note) VALUES ('rolled back');",
            _sql.Connection,
            transaction))
        {
            await insert.ExecuteNonQueryAsync();
        }

        await transaction.RollbackAsync();

        Assert.Equal(0, await _sql.ScalarAsync<long>("SELECT count(*) FROM mlr_fixture_rollback_probe"));
    }

    [Fact]
    public async Task Invalid_sql_surfaces_a_postgres_error()
    {
        var exception = await Assert.ThrowsAsync<PostgresException>(
            () => _sql.ApplyAsync("SELECT * FROM mlr_does_not_exist;"));

        Assert.Equal("42P01", exception.SqlState);
    }

    [Fact]
    public async Task Shared_service_isolates_simultaneous_fixtures()
    {
        // Caller-owned explicit connections retain the existing contract.
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PostgresFixture.ConnectionStringEnvironmentVariable)))
            return;

        await _sql.ApplyAsync("CREATE TABLE mailer_isolation_probe (id integer)");
        await using var second = await PostgresFixture.StartAsync();
        var firstSettings = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString);
        var secondSettings = new NpgsqlConnectionStringBuilder(second.ConnectionString);
        Assert.Equal(firstSettings.Host, secondSettings.Host);
        Assert.Equal(firstSettings.Port, secondSettings.Port);
        Assert.NotEqual(firstSettings.Database, secondSettings.Database);
        await using var secondSql = new SqlMigrationFixture(second.ConnectionString);
        await secondSql.OpenAsync();
        Assert.Equal(0L, await secondSql.ScalarAsync<long>(
            "SELECT count(*) FROM information_schema.tables WHERE table_name = 'mailer_isolation_probe'"));
    }

    [Fact]
    public async Task Unreachable_connection_fails_instead_of_passing_silently()
    {
        const string unreachable =
            "Host=127.0.0.1;Port=1;Database=mailer_test;Username=postgres;Password=***;Timeout=2";

        await Assert.ThrowsAnyAsync<Exception>(async () => await PostgresFixture.StartAsync(unreachable));
    }
}