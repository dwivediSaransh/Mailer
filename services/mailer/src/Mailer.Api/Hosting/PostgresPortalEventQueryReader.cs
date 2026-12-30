using System.Text.Json;
using Mailer.Api.Endpoints;
using Mailer.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;

namespace Mailer.Api.Hosting;

internal sealed class PostgresPortalEventQueryReader(MailerDbContext context)
    : EventQueryEndpoints.IEventQueryReader, IAsyncDisposable
{
    private readonly EventQueryReader _reader = new(context);

    internal static void Register(IServiceCollection services, string connectionString)
    {
        var options = new DbContextOptionsBuilder<MailerDbContext>().UseNpgsql(connectionString).Options;
        services.AddKeyedScoped<EventQueryEndpoints.IEventQueryReader>(PortalEndpoints.EventReaderKey,
            (_, _) => new PostgresPortalEventQueryReader(new MailerDbContext(options)));
    }

    public async Task<EventQueryEndpoints.EventQueryResponse> ReadAsync(
        EventQueryEndpoints.EventQueryRequest query, CancellationToken cancellationToken = default)
    {
        var page = await _reader.ReadAsync(
            EventQuery.Create(query.Tenant, query.App, query.MessageId, query.RecipientId, query.Cursor, query.Limit),
            cancellationToken);
        var items = page.Items.Select(row => new EventQueryEndpoints.EventQueryItemDto(
            row.EventId,
            row.MessageId,
            row.RecipientId,
            row.AttemptId,
            JsonNamingPolicy.SnakeCaseLower.ConvertName(row.Type.ToString()),
            row.OccurredAt,
            row.ObservedAt,
            JsonNamingPolicy.SnakeCaseLower.ConvertName(row.ProvenanceClass.ToString()),
            row.StreamId)).ToArray();

        return new EventQueryEndpoints.EventQueryResponse(items, page.NextCursor, page.HasMore, page.Limit);
    }

    public ValueTask DisposeAsync() => context.DisposeAsync();
}
