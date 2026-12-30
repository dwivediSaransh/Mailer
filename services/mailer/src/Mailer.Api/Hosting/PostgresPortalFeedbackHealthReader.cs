using Mailer.Api.Endpoints;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;

namespace Mailer.Api.Hosting;

internal sealed class PostgresPortalFeedbackHealthReader(MailerDbContext context, TimeProvider clock)
    : PortalEndpoints.IPortalFeedbackHealthReader, IAsyncDisposable
{
    private readonly KpiRollupStore _store = new(context);

    internal static void Register(IServiceCollection services, string connectionString)
    {
        var options = new DbContextOptionsBuilder<MailerDbContext>().UseNpgsql(connectionString).Options;
        services.AddScoped<PortalEndpoints.IPortalFeedbackHealthReader>(provider =>
            new PostgresPortalFeedbackHealthReader(
                new MailerDbContext(options), provider.GetService<TimeProvider>() ?? TimeProvider.System));
    }

    public async Task<PortalEndpoints.FeedbackHealthRead> ReadAsync(Scope scope, CancellationToken cancellationToken)
    {
        var counts = await _store.ReadFeedbackObservationsAsync(scope, clock.GetUtcNow(), cancellationToken);
        return new PortalEndpoints.FeedbackHealthRead(
            counts.FromInclusive, counts.ToExclusive, counts.LatestObservedAt,
            counts.RemoteAccepted, counts.Delays, counts.Bounces, counts.Complaints);
    }

    public ValueTask DisposeAsync() => context.DisposeAsync();
}
