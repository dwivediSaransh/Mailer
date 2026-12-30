using Mailer.Api.Endpoints;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;

namespace Mailer.Api.Hosting;

internal sealed class PostgresPortalDomainStatusReader(MailerDbContext context)
    : PortalEndpoints.IPortalDomainStatusReader, IAsyncDisposable
{
    private readonly DomainChallengeStore _store = new(context);

    internal static void Register(IServiceCollection services, string connectionString)
    {
        var options = new DbContextOptionsBuilder<MailerDbContext>().UseNpgsql(connectionString).Options;
        services.AddScoped<PortalEndpoints.IPortalDomainStatusReader>(
            _ => new PostgresPortalDomainStatusReader(new MailerDbContext(options)));
    }

    public async Task<PortalEndpoints.DomainStatusRead?> ReadAsync(
        Scope scope, Guid id, CancellationToken cancellationToken)
    {
        var challenge = await _store.GetAsync(scope, id, cancellationToken);
        return challenge is null
            ? null
            : new PortalEndpoints.DomainStatusRead(challenge.Id, challenge.Scope, challenge.Domain, challenge.Status,
                challenge.LastCheckedAt, challenge.VerifiedAt);
    }

    public ValueTask DisposeAsync() => context.DisposeAsync();
}
