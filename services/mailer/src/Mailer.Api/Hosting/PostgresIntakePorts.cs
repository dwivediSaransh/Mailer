using System.Globalization;
using System.Net;
using Mailer.Application.Intake;
using Mailer.Application.Status;
using Mailer.Application.Templates;
using Mailer.Domain.Templates;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Mailer.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mailer.Api.Hosting;

internal sealed class PostgresIntakePorts(MailerDbContext context, int quotaLimit) :
    IIntakeStore, IIntakeTransaction, IIntakeQuota, IMessageStatusReader, IScopedSenderIdentityReader,
    IScopedTemplateVersionReader
{
    private readonly IntakeStore _intake = new(context);
    private readonly QuotaReservationStore _quota = new(context);
    private readonly MessageStatusReader _status = new(context);
    private readonly TemplateStore _templates = new(context);

    internal static void Register(IServiceCollection services, string? connectionString, string? quotaLimit)
    {
        NpgsqlConnectionStringBuilder connection = RequireLocalConnection(connectionString);
        if (!int.TryParse(quotaLimit, NumberStyles.None, CultureInfo.InvariantCulture, out int limit) || limit <= 0)
        {
            throw new InvalidOperationException("Local PostgreSQL intake requires a positive LocalQuotaLimit.");
        }

        services.AddDbContext<MailerDbContext>(options => options.UseNpgsql(connection.ConnectionString));
        services.AddScoped(provider => new PostgresIntakePorts(provider.GetRequiredService<MailerDbContext>(), limit));
        services.AddScoped<IIntakeStore>(provider => provider.GetRequiredService<PostgresIntakePorts>());
        services.AddScoped<IIntakeTransaction>(provider => provider.GetRequiredService<PostgresIntakePorts>());
        services.AddScoped<IIntakeQuota>(provider => provider.GetRequiredService<PostgresIntakePorts>());
        services.AddScoped<IMessageStatusReader>(provider => provider.GetRequiredService<PostgresIntakePorts>());
        services.AddScoped<IScopedSenderIdentityReader>(provider => provider.GetRequiredService<PostgresIntakePorts>());
        services.AddScoped<IScopedTemplateVersionReader>(provider => provider.GetRequiredService<PostgresIntakePorts>());
    }

    private static NpgsqlConnectionStringBuilder RequireLocalConnection(string? value)
    {
        NpgsqlConnectionStringBuilder connection;
        try
        {
            connection = new NpgsqlConnectionStringBuilder(value);
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("Local PostgreSQL intake has an invalid MailerIntake connection string.");
        }

        if (!IPAddress.TryParse(connection.Host, out IPAddress? host) || !IPAddress.IsLoopback(host) ||
            connection.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(connection.Database))
        {
            throw new InvalidOperationException(
                "Local PostgreSQL intake requires one numeric loopback MailerIntake endpoint and an explicit database.");
        }

        return connection;
    }

    public async Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParseExact(command.VerifiedSenderIdentityId, "D", out Guid senderId) || senderId == Guid.Empty)
        {
            throw new InvalidOperationException("Local PostgreSQL intake requires an authorized sender UUID.");
        }

        IntakeStoreResult result = await _intake.SubmitWithVerifiedSenderAsync(
            command.Message, senderId, command.IdempotencyKey, command.KeyExpiresAt, command.Now, cancellationToken);
        IntakeDecision decision = result.Decision switch
        {
            IntakeStoreDecision.Accepted => IntakeDecision.Accepted,
            IntakeStoreDecision.Duplicate => IntakeDecision.Duplicate,
            IntakeStoreDecision.Conflict => IntakeDecision.Conflict,
            _ => throw new InvalidOperationException("The intake store returned an unknown decision."),
        };
        return new IntakeResult(result.MessageId, result.ContentHash, result.ObservedAt, decision);
    }

    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, Func<T, bool> shouldCommit,
        CancellationToken cancellationToken = default) =>
        _intake.ExecuteInTransactionAsync(action, shouldCommit, cancellationToken);

    public Task<QuotaReservationResult> ReserveAsync(Scope scope, string reservationKey, int units, DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        _quota.ReserveAsync(scope, reservationKey, units, quotaLimit, now, cancellationToken);

    public async Task<SenderIdentity?> FindVerifiedAsync(
        Scope scope, string senderIdentityId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(senderIdentityId, "D", out Guid id) || id == Guid.Empty)
        {
            return null;
        }

        string? method = await context.SenderIdentities.AsNoTracking()
            .Where(sender => sender.Id == id && sender.TenantId == scope.Tenant && sender.AppId == scope.App &&
                sender.StreamId == scope.Stream && sender.Verification == SenderVerificationStatus.Verified)
            .Select(sender => sender.VerificationMethod)
            .SingleOrDefaultAsync(cancellationToken);

        return method is not null &&
            SenderIdentity.TryCreate(scope, SenderVerificationStatus.Verified, method, out SenderIdentity identity)
            ? identity : null;
    }

    public async Task<(TemplateVersion? Version, TemplateVariableSchema? Schema)> ReadPublishedAsync(
        Scope scope, string templateId, int templateVersion, CancellationToken cancellationToken)
    {
        var published = await _templates.GetPublishedWithSchemaAsync(scope, templateId, templateVersion, cancellationToken)
            .ConfigureAwait(false);
        return (published?.Version, published?.Schema);
    }

    public async Task<MessageStatus?> ReadAsync(MessageStatusQuery query, CancellationToken cancellationToken = default)
    {
        MessageStatusResult? result = await _status.ReadAsync(query.MessageId, query.Tenant, query.App, cancellationToken);
        return result is null ? null : new MessageStatus(result.MessageId, result.Recipients.Select(row => new RecipientStatus
        {
            MessageId = row.MessageId,
            RecipientId = row.RecipientId,
            Status = row.Status,
            LastAttemptId = row.LastAttemptId,
            UpdatedAt = row.UpdatedAt,
        }).ToArray());
    }
}
