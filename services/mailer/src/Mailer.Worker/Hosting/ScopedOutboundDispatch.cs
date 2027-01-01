using System;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Dispatch;
using Mailer.Application.Routing;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Infrastructure;
using Mailer.Ports;
using Mailer.Transport.Fake;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Postgres = Mailer.Persistence.PostgreSql;

namespace Mailer.Worker.Hosting;

/// <summary>
/// Reusable one-pass host composition for an already claimed broker <see cref="DispatchLease"/>
/// against real scoped PostgreSQL state, guarded by <see cref="PostgresAttemptSubmitFence"/> and
/// <see cref="Postgres.AttemptHandoffStore"/>.
/// </summary>
public sealed class ScopedOutboundDispatch
{
    private readonly IDbContextFactory<Postgres.MailerDbContext> _contexts;
    private readonly Scope _scope;
    private readonly RouteVersion _route;
    private readonly IEmailTransport _transport;
    private readonly RoutePauseService _pauses;
    private readonly RouteHealthService _health;
    private readonly string _handoffNamespace;
    private readonly string _callbackNamespace;
    private readonly TimeProvider _clock;
    private readonly PinnedDispatchPayloadReader _payloadReader;
    private readonly PostgresAttemptSubmitFence _submitFence;
    private readonly IDispatchAdmissionStore _admission;
    private readonly Func<AttemptSnapshot, bool>? _snapshotGuard;

    public ScopedOutboundDispatch(
        IDbContextFactory<Postgres.MailerDbContext> contexts,
        IDataProtectionProvider dataProtection,
        Scope scope,
        RouteVersion route,
        IEmailTransport transport,
        RoutePauseService pauses,
        RouteHealthService health,
        string handoffNamespace,
        string callbackNamespace,
        TimeProvider? clock = null,
        Func<AttemptSnapshot, bool>? snapshotGuard = null)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(dataProtection);
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(pauses);
        ArgumentNullException.ThrowIfNull(health);

        if (scope == default)
        {
            throw new ArgumentException("A scoped outbound dispatch requires a tenant, application and stream.", nameof(scope));
        }

        if (route.Scope != scope)
        {
            throw new ArgumentException("The trusted route scope must match the dispatch scope.", nameof(route));
        }

        if (string.IsNullOrWhiteSpace(handoffNamespace))
        {
            throw new ArgumentException("A handoff provenance namespace is required.", nameof(handoffNamespace));
        }

        if (string.IsNullOrWhiteSpace(callbackNamespace))
        {
            throw new ArgumentException("A callback provenance namespace is required.", nameof(callbackNamespace));
        }

        _contexts = contexts;
        _scope = scope;
        _route = route;
        _transport = transport;
        _pauses = pauses;
        _health = health;
        _handoffNamespace = handoffNamespace;
        _callbackNamespace = callbackNamespace;
        _clock = clock ?? TimeProvider.System;
        _snapshotGuard = snapshotGuard;

        var renderReader = new ProtectedRenderSnapshotReader(contexts, dataProtection);
        _payloadReader = new PinnedDispatchPayloadReader(contexts, renderReader);
        _submitFence = new PostgresAttemptSubmitFence(contexts, _clock);
        _admission = new PostgresDispatchAdmissionAdapter(contexts, scope, route);
    }

    /// <summary>
    /// Runs one guarded outbound dispatch pass for an already claimed broker <paramref name="lease"/>.
    /// </summary>
    public Task<DispatchWorkerResult> RunOnceAsync(
        DispatchLease lease,
        PinnedTransactionalHeaders headers,
        string leaseOwner,
        TimeSpan leaseDuration,
        int attemptNumber,
        DateTimeOffset retryExpiresAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(headers);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(lease.DispatchId))
        {
            return Task.FromResult(Rejected(Guid.Empty, "The broker dispatch id is required; nothing was claimed, read or written."));
        }

        if (string.IsNullOrWhiteSpace(lease.LeaseId))
        {
            return Task.FromResult(Rejected(Guid.Empty, "The broker lease id is required; nothing was claimed, read or written."));
        }

        if (lease.FencingToken <= 0)
        {
            return Task.FromResult(Rejected(Guid.Empty, "The broker fencing token must be positive; nothing was claimed, read or written."));
        }

        if (!Guid.TryParseExact(lease.AttemptId, "N", out Guid logicalAttemptId) || logicalAttemptId == Guid.Empty)
        {
            return Task.FromResult(Rejected(Guid.Empty, "The broker lease attempt id must be a non-empty UUID in N format; nothing was claimed, read or written."));
        }

        if (lease.ExpiresAt == default)
        {
            return Task.FromResult(Rejected(logicalAttemptId, "The broker lease requires an explicit expiration timestamp; nothing was claimed, read or written."));
        }

        if (!RouteVersionId.TryCreate(lease.RouteVersionId, out RouteVersionId leaseRouteId) || leaseRouteId != _route.Id)
        {
            return Task.FromResult(Rejected(logicalAttemptId, "The broker lease route version does not match the pinned route; nothing was claimed, read or written."));
        }

        if (headers.Scope != _scope
            || headers.RouteVersion != _route.Id
            || !string.Equals(headers.RouteOptionsRef, _route.OptionsRef, StringComparison.Ordinal)
            || headers.SenderId == Guid.Empty
            || headers.MailClass != UnsubscribeMailClass.Transactional)
        {
            return Task.FromResult(Rejected(logicalAttemptId, "The transactional headers do not match the trusted scope and pinned route; nothing was claimed, read or written."));
        }

        if (attemptNumber <= 0)
        {
            return Task.FromResult(Rejected(logicalAttemptId, "The attempt number must be positive; nothing was claimed, read or written."));
        }

        if (retryExpiresAt == default)
        {
            return Task.FromResult(Rejected(logicalAttemptId, "An explicit retry expiration timestamp is required; nothing was claimed, read or written."));
        }

        var snapshots = new TrustedAttemptSnapshotStore(
            new PinnedAttemptSnapshotStore(
                _contexts,
                _payloadReader,
                lease,
                _scope,
                headers,
                attemptNumber,
                retryExpiresAt,
                _clock),
            _scope,
            _route,
            _transport is FakeEmailTransport || string.Equals(_route.TransportKey, "fake", StringComparison.Ordinal),
            _snapshotGuard);

        DispatchWorker worker = _submitFence.CreateGuardedWorker(
            snapshots,
            _admission,
            _transport,
            _route,
            _handoffNamespace,
            _callbackNamespace,
            _pauses,
            _health);

        return worker.RunOnceAsync(
            new DispatchWorkItem(logicalAttemptId, leaseOwner, leaseDuration, lease.ExpiresAt),
            cancellationToken);
    }

    /// <summary>
    /// Recovers an expired submit-fenced attempt without depending on payload eligibility or invoking transport.
    /// </summary>
    public Task<MarkedAttemptRecoveryResult> RecoverExpiredMarkedAttemptAsync(
        Guid attemptId,
        string recoveryOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default) =>
        _submitFence.RecoverExpiredMarkedAttemptAsync(
            attemptId,
            recoveryOwner,
            leaseDuration,
            _route,
            _handoffNamespace,
            _callbackNamespace,
            cancellationToken);

    private static DispatchWorkerResult Rejected(Guid attemptId, string reason) =>
        new(DispatchWorkerStatus.Rejected, attemptId, null, null, reason, 0);

    private static bool RoutesMatch(RouteVersion candidate, RouteVersion trusted) =>
        candidate.Scope == trusted.Scope
        && candidate.Id == trusted.Id
        && string.Equals(candidate.TransportKey, trusted.TransportKey, StringComparison.Ordinal)
        && string.Equals(candidate.InstanceId, trusted.InstanceId, StringComparison.Ordinal)
        && string.Equals(candidate.OptionsRef, trusted.OptionsRef, StringComparison.Ordinal)
        && string.Equals(candidate.SecretRef, trusted.SecretRef, StringComparison.Ordinal)
        && candidate.Limits == trusted.Limits
        && candidate.IsEnabled == trusted.IsEnabled
        && candidate.Verification == trusted.Verification;

    /// <summary>
    /// Enforces the local fixture recipient restriction (.test or .invalid) before reservation.
    /// </summary>
    public static bool IsLocalFixtureRecipientAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        string trimmed = address.Trim();
        if (trimmed.Any(char.IsWhiteSpace) || trimmed.Any(char.IsControl)
            || trimmed.Any(c => c is ',' or ';' or '<' or '>' or '"' or '\\'))
        {
            return false;
        }

        int at = trimmed.IndexOf('@');
        if (at <= 0 || at != trimmed.LastIndexOf('@') || at == trimmed.Length - 1)
        {
            return false;
        }

        string domain = trimmed[(at + 1)..];
        return domain.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase)
            || domain.EndsWith(".test", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class TrustedAttemptSnapshotStore(
        PinnedAttemptSnapshotStore inner,
        Scope trustedScope,
        RouteVersion trustedRoute,
        bool enforceLocalFixtureRecipient,
        Func<AttemptSnapshot, bool>? snapshotGuard) : IAttemptSnapshotStore
    {
        public async Task<AttemptSnapshot?> LoadAsync(Guid attemptId, CancellationToken cancellationToken = default)
        {
            AttemptSnapshot? snapshot = await inner.LoadAsync(attemptId, cancellationToken).ConfigureAwait(false);
            if (snapshot is null)
            {
                return null;
            }

            if (snapshot.Scope != trustedScope
                || !RoutesMatch(snapshot.Route, trustedRoute)
                || !snapshot.Route.IsEnabled
                || snapshot.Route.Verification != RouteVerificationState.Verified)
            {
                return null;
            }

            if (enforceLocalFixtureRecipient && !IsLocalFixtureRecipientAddress(snapshot.Recipient))
            {
                return null;
            }

            if (snapshotGuard is not null && !snapshotGuard(snapshot))
            {
                return null;
            }

            return snapshot;
        }
    }

    private sealed class PostgresDispatchAdmissionAdapter(
        IDbContextFactory<Postgres.MailerDbContext> contexts,
        Scope trustedScope,
        RouteVersion trustedRoute) : IDispatchAdmissionStore
    {
        public async Task<AdmissionSnapshot> ReadSnapshotAsync(
            AdmissionRequest request,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.Scope != trustedScope || !RoutesMatch(request.Route, trustedRoute))
            {
                throw new InvalidOperationException(
                    "The admission request scope or route does not match the trusted host pair.");
            }

            await using var context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            Postgres.PersistedAdmissionSnapshot persisted = await new Postgres.DispatchAdmissionStore(context)
                .ReadSnapshotAsync(
                    request.AttemptId,
                    request.LeaseOwner,
                    request.Fence,
                    trustedScope,
                    request.Recipient,
                    now,
                    cancellationToken)
                .ConfigureAwait(false);

            return new AdmissionSnapshot(
                persisted.LeaseExists,
                persisted.LeaseOwner,
                persisted.Fence,
                persisted.LeaseExpiresAt,
                persisted.IsTerminal,
                persisted.SuppressionMatches);
        }
    }
}
