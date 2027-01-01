using Mailer.Application.Templates;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Microsoft.EntityFrameworkCore;
using Postgres = Mailer.Persistence.PostgreSql;

namespace Mailer.Worker.Hosting;

/// <summary>
/// Read-only worker host component that loads an existing pinned outbox dispatch and its
/// authenticated frozen render snapshot for a single <see cref="DispatchLease"/> within an
/// independently trusted worker <see cref="Scope"/>.
/// </summary>
public sealed class PinnedDispatchPayloadReader
{
    private readonly IDbContextFactory<Postgres.MailerDbContext> _contexts;
    private readonly ProtectedRenderSnapshotReader _renderReader;

    /// <summary>Initializes a read-only reader from existing DbContext factory and snapshot reader instances.</summary>
    public PinnedDispatchPayloadReader(
        IDbContextFactory<Postgres.MailerDbContext> contexts,
        ProtectedRenderSnapshotReader renderReader)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(renderReader);
        _contexts = contexts;
        _renderReader = renderReader;
    }

    /// <summary>
    /// Loads the pinned outbox projection and then its authenticated frozen render for <paramref name="lease"/>
    /// in <paramref name="scope"/> at <paramref name="now"/>, returning <see langword="null"/> if the lease is
    /// expired, no matching pin exists, or no protected render snapshot exists.
    /// </summary>
    public async Task<PinnedDispatchPayload?> ReadAsync(
        DispatchLease lease,
        Scope scope,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);

        if (scope == default)
        {
            throw new ArgumentException("A scoped pinned dispatch read requires a tenant, application and stream.", nameof(scope));
        }

        if (now == default)
        {
            throw new ArgumentException("An explicit evaluation timestamp is required.", nameof(now));
        }

        if (string.IsNullOrWhiteSpace(lease.DispatchId))
        {
            throw new ArgumentException("The dispatch lease must include a broker dispatch id.", nameof(lease));
        }

        if (string.IsNullOrWhiteSpace(lease.LeaseId))
        {
            throw new ArgumentException("The dispatch lease must include a lease id.", nameof(lease));
        }

        if (lease.FencingToken <= 0)
        {
            throw new ArgumentException("The dispatch lease must include a positive fencing token.", nameof(lease));
        }

        if (!Guid.TryParseExact(lease.AttemptId, "N", out Guid dispatchId) || dispatchId == Guid.Empty)
        {
            throw new ArgumentException("The dispatch lease AttemptId must be a non-empty UUID in N format.", nameof(lease));
        }

        RouteVersionId expectedRoute = RouteVersionId.Create(lease.RouteVersionId);

        if (lease.ExpiresAt == default)
        {
            throw new ArgumentException("The dispatch lease must include an explicit expiration timestamp.", nameof(lease));
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (lease.ExpiresAt <= now)
        {
            return null;
        }

        Postgres.PinnedOutboxDispatch? dispatch;
        await using (var context = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            dispatch = await new Postgres.OutboxRouteStore(context)
                .ReadPinnedDispatchAsync(scope, dispatchId, expectedRoute, now, cancellationToken)
                .ConfigureAwait(false);
        }

        if (dispatch is null)
        {
            return null;
        }

        RenderSnapshotEnvelope? render = await _renderReader
            .ReadAsync(dispatch.MessageId, scope, cancellationToken)
            .ConfigureAwait(false);

        return render is null ? null : new PinnedDispatchPayload(dispatch, render);
    }
}

/// <summary>
/// Read-only pair of a verified pinned outbox dispatch and its authenticated frozen render snapshot.
/// </summary>
public sealed record PinnedDispatchPayload(
    Postgres.PinnedOutboxDispatch Dispatch,
    RenderSnapshotEnvelope Render)
{
    /// <summary>Formats non-PII identifiers without exposing recipient addresses or message bodies.</summary>
    public override string ToString() =>
        $"PinnedDispatchPayload {{ DispatchId = {Dispatch.DispatchId}, MessageId = {Dispatch.MessageId}, RecipientId = {Dispatch.RecipientId}, SenderId = {Dispatch.SenderId}, RouteVersion = {Dispatch.RouteVersion}, TemplateId = {Render.TemplateId}, TemplateVersion = {Render.TemplateVersion} }}";
}
