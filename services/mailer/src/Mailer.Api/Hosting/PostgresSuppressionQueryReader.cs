using System.Data.Common;
using Mailer.Api.Endpoints;
using Mailer.Application.Suppression;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;

namespace Mailer.Api.Hosting;

internal sealed class PostgresSuppressionQueryReader(MailerDbContext context)
    : PortalEndpoints.IPortalSuppressionPageReader, IAsyncDisposable
{
    private readonly SuppressionStore _store = new(context);

    internal static void Register(IServiceCollection services, string connectionString)
    {
        // Keep this context tied to the named read credential and owned by the request scope.
        var options = new DbContextOptionsBuilder<MailerDbContext>().UseNpgsql(connectionString).Options;
        services.AddScoped<ISuppressionQueryReader>(_ => new PostgresSuppressionQueryReader(new MailerDbContext(options)));
    }

    public Task<IReadOnlyList<SuppressionRecord>> ListAsync(Scope scope, CancellationToken cancellationToken = default) =>
        ReadAsync(() => _store.ListAsync(scope, cancellationToken: cancellationToken));

    public Task<SuppressionRecord?> FindByIdAsync(Guid id, Scope scope, CancellationToken cancellationToken = default) =>
        ReadAsync(() => _store.FindByIdAsync(id, scope, cancellationToken));

    public Task<IReadOnlyList<SuppressionRecord>> ReadPageAsync(
        Scope scope, SuppressionReason? reason, (DateTimeOffset CreatedAt, Guid Id)? after, int limit,
        CancellationToken cancellationToken) =>
        ReadAsync(() => _store.ListPageAsync(scope, reason, after, limit, cancellationToken));

    public ValueTask DisposeAsync() => context.DisposeAsync();

    private static async Task<TResult> ReadAsync<TResult>(Func<Task<TResult>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception error) when (error is DbException or TimeoutException)
        {
            // PostgreSQL errors can contain connection metadata or details about stored rows.
            throw new InvalidOperationException("The suppression read store is unavailable.");
        }
    }
}
