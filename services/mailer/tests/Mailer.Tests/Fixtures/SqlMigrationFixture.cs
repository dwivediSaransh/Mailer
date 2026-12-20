using Npgsql;

namespace Mailer.Tests.Fixtures;

/// <summary>
/// Executes test SQL against an open connection and exposes the transaction handle used by
/// the rollback assertions. No application tables are created by this fixture itself.
/// </summary>
public sealed class SqlMigrationFixture : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;

    public SqlMigrationFixture(string connectionString) => _connection = new NpgsqlConnection(connectionString);

    public NpgsqlConnection Connection => _connection;

    public async Task OpenAsync(CancellationToken cancellationToken = default) => await _connection.OpenAsync(cancellationToken);

    public async Task ApplyAsync(string sql, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(sql, _connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<T?> ScalarAsync<T>(string sql, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(sql, _connection);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is T typed ? typed : default;
    }

    public ValueTask<NpgsqlTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
        => _connection.BeginTransactionAsync(cancellationToken);

    public ValueTask DisposeAsync()
    {
        _connection.Dispose();
        return ValueTask.CompletedTask;
    }
}