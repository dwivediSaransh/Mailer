using Mailer.Api.Endpoints;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;

namespace Mailer.Api.Hosting;

internal sealed class PostgresPortalSupportReader(MailerDbContext context)
    : PortalEndpoints.IPortalSupportReader, IAsyncDisposable
{
    private readonly PortalSupportCaseStore _store = new(context);

    internal static void Register(IServiceCollection services, string connectionString)
    {
        var options = new DbContextOptionsBuilder<MailerDbContext>().UseNpgsql(connectionString).Options;
        services.AddScoped<PortalEndpoints.IPortalSupportReader>(
            _ => new PostgresPortalSupportReader(new MailerDbContext(options)));
    }

    public async Task<PortalEndpoints.SupportCaseRead?> ReadAndAuditAsync(
        Guid caseId, string actorId, TenantId tenant, AppId app, CancellationToken cancellationToken)
    {
        var result = await _store.ReadAndAuditAsync(caseId, actorId, tenant, app, cancellationToken);
        return result is null
            ? null
            : new PortalEndpoints.SupportCaseRead(result.Id, result.Tenant, result.App,
                (PortalEndpoints.SupportCaseState)result.State, (PortalEndpoints.SupportDiagnosis)result.Diagnosis);
    }

    public ValueTask DisposeAsync() => context.DisposeAsync();
}
