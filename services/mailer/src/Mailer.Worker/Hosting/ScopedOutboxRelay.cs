using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Microsoft.EntityFrameworkCore;
using Postgres = Mailer.Persistence.PostgreSql;

namespace Mailer.Worker.Hosting;

/// <summary>Composes a relay pass with one authorized scope, one pinned route and an explicit queue.</summary>
public sealed class ScopedOutboxRelay
{
    private readonly OutboxRelay _relay;

    public ScopedOutboxRelay(
        IDbContextFactory<Postgres.MailerDbContext> contexts,
        IDispatchQueue queue,
        Scope scope,
        RouteVersionId route,
        string leaseOwner,
        TimeSpan leaseDuration,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        if (scope == default)
        {
            throw new ArgumentException("A scoped relay requires a tenant, application and stream.", nameof(scope));
        }

        if (route == default)
        {
            throw new ArgumentException("A scoped relay requires an explicit route version.", nameof(route));
        }

        var time = clock ?? TimeProvider.System;
        _relay = new OutboxRelay(new Store(contexts, scope, route, time), queue, scope.Tenant.Value,
            leaseOwner, leaseDuration, route.Value, time);
    }

    public Task<OutboxRelayResult> RunOnceAsync(DateTimeOffset now, CancellationToken cancellationToken = default) =>
        _relay.RunOnceAsync(now, cancellationToken);

    private sealed class Store(
        IDbContextFactory<Postgres.MailerDbContext> contexts, Scope scope, RouteVersionId route, TimeProvider clock)
        : IOutboxDispatchStore
    {
        public async Task<OutboxClaimResult> ClaimAsync(
            string tenantId, string leaseOwner, TimeSpan leaseDuration, DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            if (!string.Equals(tenantId, scope.Tenant.Value, StringComparison.Ordinal))
            {
                return new OutboxClaimResult(OutboxClaimStatus.Rejected, null, "The tenant does not match the relay scope.");
            }

            var started = clock.GetTimestamp();
            await using var context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var result = await new Postgres.OutboxStore(context)
                .ClaimScopedAsync(scope, leaseOwner, leaseDuration, now, cancellationToken).ConfigureAwait(false);
            if (result.Claim is not { } claim)
            {
                var status = result.Status == Postgres.OutboxClaimStatus.NotAvailable
                    ? OutboxClaimStatus.NotAvailable
                    : OutboxClaimStatus.Rejected;
                return new OutboxClaimResult(status, null, result.Reason);
            }

            var routes = new Postgres.OutboxRouteStore(context);
            if (!await routes.TryPinAsync(scope, claim, route, now + clock.GetElapsedTime(started), cancellationToken)
                    .ConfigureAwait(false) ||
                now + clock.GetElapsedTime(started) >= claim.LeaseExpiresAt)
            {
                return new OutboxClaimResult(OutboxClaimStatus.Rejected, null,
                    $"Dispatch {claim.DispatchId:D} was leased but did not qualify for publication on the configured route.");
            }

            return new OutboxClaimResult(OutboxClaimStatus.Claimed,
                new OutboxClaim(
                    new OutboxDispatch(claim.DispatchId, claim.MessageId, claim.RecipientId, claim.Sequence, claim.ClaimedAt),
                    claim.LeaseOwner, claim.LeaseId, claim.LeaseExpiresAt),
                null);
        }

        public async Task<OutboxCompletionResult> CompleteSentAsync(
            Guid dispatchId, Guid leaseId, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var started = clock.GetTimestamp();
            await using var context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var assigned = await new Postgres.OutboxRouteStore(context).FindPinnedAsync(scope, dispatchId, cancellationToken)
                .ConfigureAwait(false);
            if (assigned != route)
            {
                return new OutboxCompletionResult(OutboxCompletionStatus.Rejected, dispatchId,
                    "The dispatch has no matching route assignment in the relay scope.");
            }

            var completed = await new Postgres.OutboxStore(context).CompleteAsync(
                new Postgres.OutboxCompletionRequest
                {
                    DispatchId = dispatchId,
                    LeaseId = leaseId,
                    Outcome = Postgres.OutboxOutcome.Sent
                }, now + clock.GetElapsedTime(started), cancellationToken).ConfigureAwait(false);
            var status = completed.Status switch
            {
                Postgres.OutboxCompletionStatus.Recorded => OutboxCompletionStatus.Recorded,
                Postgres.OutboxCompletionStatus.AlreadyRecorded => OutboxCompletionStatus.AlreadyRecorded,
                Postgres.OutboxCompletionStatus.LeaseLost => OutboxCompletionStatus.LeaseLost,
                _ => OutboxCompletionStatus.Rejected
            };
            return new OutboxCompletionResult(status, completed.DispatchId, completed.Reason);
        }
    }
}
