using Mailer.Api.Endpoints;
using Mailer.Application.Usage;
using Mailer.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;

namespace Mailer.Api.Hosting;

internal sealed class PostgresPortalUsageQueryReader(MailerDbContext context) : IUsageQueryReader, IAsyncDisposable
{
    private readonly UsageStore _store = new(context);

    internal static void Register(IServiceCollection services, string connectionString)
    {
        var options = new DbContextOptionsBuilder<MailerDbContext>().UseNpgsql(connectionString).Options;
        services.AddKeyedScoped<IUsageQueryReader>(typeof(PortalEndpoints),
            (_, _) => new PostgresPortalUsageQueryReader(new MailerDbContext(options)));
    }

    public async Task<UsageQueryResult> ReadAsync(UsageQuery query, CancellationToken cancellationToken = default)
    {
        var from = query.Period.FromInclusive ?? throw new InvalidOperationException("Missing usage window start.");
        var to = query.Period.ToExclusive ?? throw new InvalidOperationException("Missing usage window end.");
        var (totals, days) = await _store.GetWindowPageAsync(
            query.Scope, from, to, query.Cursor?.PeriodDate, query.Limit + 1, cancellationToken);

        var items = days.Take(query.Limit).Select(day => new UsageBucket(
            day.Date, query.Scope.Tenant.Value, query.Scope.App.Value, query.Scope.Stream.Value,
            UsageTotals.FromSummary(day.Summary))).ToArray();
        var hasMore = days.Count > query.Limit;
        return new UsageQueryResult(query.Scope, from, to, UsageTotals.FromSummary(totals), items,
            hasMore ? items[^1].ToCursor().Encode() : null, hasMore, query.Limit);
    }

    public ValueTask DisposeAsync() => context.DisposeAsync();
}
