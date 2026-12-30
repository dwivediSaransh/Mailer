using System.Data;
using System.Security.Claims;
using Mailer.Api.Endpoints;
using Mailer.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;

namespace Mailer.Api.Hosting;

internal sealed class PostgresPortalGrantResolver(MailerDbContext context)
    : PortalEndpoints.IPortalGrantResolver, IAsyncDisposable
{
    private readonly PortalSessionSelectionStore _selections = new(context);
    private readonly CustomerStore _customers = new(context);

    internal static void Register(IServiceCollection services, string connectionString)
    {
        var options = new DbContextOptionsBuilder<MailerDbContext>().UseNpgsql(connectionString).Options;
        services.AddScoped<PortalEndpoints.IPortalGrantResolver>(
            _ => new PostgresPortalGrantResolver(new MailerDbContext(options)));
    }

    public async Task<PortalEndpoints.PortalGrant?> ResolveAsync(
        ClaimsPrincipal session, CancellationToken cancellationToken)
    {
        var authenticated = session.Identities.Where(identity => identity.IsAuthenticated).Take(2).ToArray();
        if (authenticated.Length != 1)
            return null;

        var subjects = authenticated[0].FindAll(ClaimTypes.NameIdentifier).Take(2).ToArray();
        var handles = authenticated[0].FindAll(PortalEndpoints.SessionSelectionClaimType).Take(2).ToArray();
        if (subjects.Length != 1 || handles.Length != 1 ||
            !string.Equals(subjects[0].Issuer, handles[0].Issuer, StringComparison.Ordinal) ||
            !Guid.TryParseExact(handles[0].Value, "D", out var selectionId))
            return null;

        await using var snapshot = await context.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead, cancellationToken);
        var selection = await _selections.ReadCurrentAsync(
            selectionId, subjects[0].Issuer, subjects[0].Value, cancellationToken);
        if (selection is null)
            return null;

        PortalEndpoints.PortalGrant grant;
        if (selection.IsSupportOperator)
        {
            grant = new PortalEndpoints.PortalGrant(selection.Scope, selection.ActorId, IsSupportOperator: true);
        }
        else
        {
            var membership = await _customers.GetActivePortalMembershipAsync(
                selection.Scope, selection.ActorId, cancellationToken);
            if (membership is not { ExternalActivationEnabled: true })
                return null;

            grant = new PortalEndpoints.PortalGrant(
                selection.Scope, selection.ActorId, membership.Role, CanReadProjectLog: selection.CanReadProjectLog);
        }

        await snapshot.CommitAsync(cancellationToken);
        return grant;
    }

    public ValueTask DisposeAsync() => context.DisposeAsync();
}
