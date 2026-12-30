using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// PostgreSQL-backed store for <see cref="DomainChallenge"/> records over
/// <c>mailer_domain_challenges</c>. Enforces scope isolation on reads/updates and exclusive
/// verification-token ownership via <c>ux_mailer_domain_challenges_token</c>.
/// </summary>
public sealed class DomainChallengeStore
{
    private readonly MailerDbContext _context;

    public DomainChallengeStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Persists a new <see cref="DomainChallenge"/>. Throws <see cref="InvalidOperationException"/>
    /// if the challenge ID or verification token is already owned.
    /// </summary>
    public async Task<DomainChallenge> CreateAsync(
        DomainChallenge challenge,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(challenge);

        var database = (NpgsqlConnection)_context.Database.GetDbConnection();
        if (database.State != ConnectionState.Open)
        {
            await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        const string sql = """
            INSERT INTO mailer_domain_challenges (
                id,
                tenant_id,
                app_id,
                stream_id,
                domain,
                verification_token,
                status,
                created_at,
                last_checked_at,
                verified_at,
                failure_reason)
            VALUES (
                @id,
                @tenant_id,
                @app_id,
                @stream_id,
                @domain,
                @verification_token,
                @status,
                @created_at,
                @last_checked_at,
                @verified_at,
                @failure_reason);
            """;

        await using var command = database.CreateCommand();
        command.CommandText = sql;
        AddChallengeParameters(command, challenge);

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return challenge;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new InvalidOperationException(
                "Verification token or challenge identifier is already owned.",
                ex);
        }
    }

    /// <summary>
    /// Returns the challenge for <paramref name="challengeId"/> only when it belongs to
    /// <paramref name="scope"/>; returns null for missing or foreign-scope challenges.
    /// </summary>
    public async Task<DomainChallenge?> GetAsync(
        Scope scope,
        Guid challengeId,
        CancellationToken cancellationToken = default)
    {
        if (scope == default)
        {
            throw new ArgumentException("A non-default tenancy scope is required.", nameof(scope));
        }

        if (challengeId == Guid.Empty)
        {
            return null;
        }

        var database = (NpgsqlConnection)_context.Database.GetDbConnection();
        if (database.State != ConnectionState.Open)
        {
            await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        const string sql = """
            SELECT
                id,
                tenant_id,
                app_id,
                stream_id,
                domain,
                verification_token,
                status,
                created_at,
                last_checked_at,
                verified_at,
                failure_reason
            FROM mailer_domain_challenges
            WHERE id = @id
              AND tenant_id = @tenant_id
              AND app_id = @app_id
              AND stream_id = @stream_id;
            """;

        await using var command = database.CreateCommand();
        command.CommandText = sql;
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = challengeId });
        command.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = scope.Tenant.Value });
        command.Parameters.Add(new NpgsqlParameter("app_id", NpgsqlDbType.Text) { Value = scope.App.Value });
        command.Parameters.Add(new NpgsqlParameter("stream_id", NpgsqlDbType.Text) { Value = scope.Stream.Value });

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadChallenge(reader);
    }

    /// <summary>
    /// Looks up any challenge owning <paramref name="verificationToken"/> to enforce cross-scope
    /// and cross-domain ownership denial.
    /// </summary>
    public async Task<DomainChallenge?> FindByTokenAsync(
        string verificationToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(verificationToken))
        {
            return null;
        }

        var database = (NpgsqlConnection)_context.Database.GetDbConnection();
        if (database.State != ConnectionState.Open)
        {
            await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        const string sql = """
            SELECT
                id,
                tenant_id,
                app_id,
                stream_id,
                domain,
                verification_token,
                status,
                created_at,
                last_checked_at,
                verified_at,
                failure_reason
            FROM mailer_domain_challenges
            WHERE verification_token = @verification_token;
            """;

        await using var command = database.CreateCommand();
        command.CommandText = sql;
        command.Parameters.Add(new NpgsqlParameter("verification_token", NpgsqlDbType.Text)
        {
            Value = verificationToken.Trim()
        });

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadChallenge(reader);
    }

    /// <summary>
    /// Persists updated verification state for a scoped <see cref="DomainChallenge"/>.
    /// </summary>
    public async Task<DomainChallenge> UpdateAsync(
        DomainChallenge challenge,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(challenge);

        var database = (NpgsqlConnection)_context.Database.GetDbConnection();
        if (database.State != ConnectionState.Open)
        {
            await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        const string sql = """
            UPDATE mailer_domain_challenges
            SET status = @status,
                last_checked_at = @last_checked_at,
                verified_at = @verified_at,
                failure_reason = @failure_reason
            WHERE id = @id
              AND tenant_id = @tenant_id
              AND app_id = @app_id
              AND stream_id = @stream_id;
            """;

        await using var command = database.CreateCommand();
        command.CommandText = sql;
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = challenge.Id });
        command.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = challenge.Scope.Tenant.Value });
        command.Parameters.Add(new NpgsqlParameter("app_id", NpgsqlDbType.Text) { Value = challenge.Scope.App.Value });
        command.Parameters.Add(new NpgsqlParameter("stream_id", NpgsqlDbType.Text) { Value = challenge.Scope.Stream.Value });
        command.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Integer) { Value = (int)challenge.Status });
        command.Parameters.Add(new NpgsqlParameter("last_checked_at", NpgsqlDbType.TimestampTz)
        {
            Value = challenge.LastCheckedAt.HasValue ? challenge.LastCheckedAt.Value : DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter("verified_at", NpgsqlDbType.TimestampTz)
        {
            Value = challenge.VerifiedAt.HasValue ? challenge.VerifiedAt.Value : DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter("failure_reason", NpgsqlDbType.Text)
        {
            Value = challenge.FailureReason is not null ? challenge.FailureReason : DBNull.Value
        });

        var updated = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (updated == 0)
        {
            throw new KeyNotFoundException($"Domain challenge '{challenge.Id}' was not found in scope '{challenge.Scope}'.");
        }

        return challenge;
    }

    private static void AddChallengeParameters(NpgsqlCommand command, DomainChallenge challenge)
    {
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = challenge.Id });
        command.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = challenge.Scope.Tenant.Value });
        command.Parameters.Add(new NpgsqlParameter("app_id", NpgsqlDbType.Text) { Value = challenge.Scope.App.Value });
        command.Parameters.Add(new NpgsqlParameter("stream_id", NpgsqlDbType.Text) { Value = challenge.Scope.Stream.Value });
        command.Parameters.Add(new NpgsqlParameter("domain", NpgsqlDbType.Text) { Value = challenge.Domain });
        command.Parameters.Add(new NpgsqlParameter("verification_token", NpgsqlDbType.Text) { Value = challenge.VerificationToken });
        command.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Integer) { Value = (int)challenge.Status });
        command.Parameters.Add(new NpgsqlParameter("created_at", NpgsqlDbType.TimestampTz) { Value = challenge.CreatedAt });
        command.Parameters.Add(new NpgsqlParameter("last_checked_at", NpgsqlDbType.TimestampTz)
        {
            Value = challenge.LastCheckedAt.HasValue ? challenge.LastCheckedAt.Value : DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter("verified_at", NpgsqlDbType.TimestampTz)
        {
            Value = challenge.VerifiedAt.HasValue ? challenge.VerifiedAt.Value : DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter("failure_reason", NpgsqlDbType.Text)
        {
            Value = challenge.FailureReason is not null ? challenge.FailureReason : DBNull.Value
        });
    }

    private static DomainChallenge ReadChallenge(NpgsqlDataReader reader)
    {
        var id = reader.GetGuid(0);
        var scope = Scope.Create(
            TenantId.Create(reader.GetString(1)),
            AppId.Create(reader.GetString(2)),
            StreamId.Create(reader.GetString(3)));
        var domain = reader.GetString(4);
        var token = reader.GetString(5);
        var status = (DomainVerificationStatus)reader.GetInt32(6);
        var createdAt = reader.GetFieldValue<DateTimeOffset>(7);
        var lastCheckedAt = reader.IsDBNull(8) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(8);
        var verifiedAt = reader.IsDBNull(9) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(9);
        var failureReason = reader.IsDBNull(10) ? null : reader.GetString(10);

        return DomainChallenge.Reconstitute(
            id,
            scope,
            domain,
            token,
            status,
            createdAt,
            lastCheckedAt,
            verifiedAt,
            failureReason);
    }
}
