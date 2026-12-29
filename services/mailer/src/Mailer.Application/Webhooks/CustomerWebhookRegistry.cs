using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Webhooks;

public sealed record CustomerWebhookDestination(Scope Scope, Uri Uri);

public sealed record CustomerWebhookRegistration(Guid Id, Scope Scope, Uri Destination, Guid SigningKeyId);

public sealed record CustomerWebhookReplay(
    Scope Scope,
    Guid EndpointId,
    Guid DeliveryId,
    WebhookDeadLetterReason DeadLetterReason,
    DateTimeOffset DeadLetteredAt,
    DateTimeOffset? ExpiresAt,
    WebhookReplayRequest Authorization);

/// <summary>
/// Local registry for authenticated, server-scoped operations. Destination approvals and replay
/// candidates come from trusted configuration and the delivery ledger respectively. Dispatch must
/// still resolve and pin public addresses through the existing webhook dispatcher.
/// </summary>
public sealed class CustomerWebhookRegistry
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly HashSet<CustomerWebhookDestination> _approved = new();
    private readonly Dictionary<Guid, Endpoint> _endpoints = new();
    private readonly HashSet<Guid> _assignedKeys = new();
    private readonly Dictionary<(Guid Endpoint, Guid Delivery), DateTimeOffset> _replays = new();

    public CustomerWebhookRegistry(IEnumerable<CustomerWebhookDestination> approved, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(approved);
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        foreach (var destination in approved)
        {
            ArgumentNullException.ThrowIfNull(destination);
            RequireScope(destination.Scope);
            if (!IsHttpsDestination(destination.Uri))
                throw new ArgumentException("An approved customer webhook needs a valid HTTPS destination.", nameof(approved));

            _approved.Add(destination);
        }
    }

    public CustomerWebhookRegistration Register(Scope scope, Uri destination, Guid signingKeyId)
    {
        RequireScope(scope);
        if (!IsHttpsDestination(destination) || !_approved.Contains(new CustomerWebhookDestination(scope, destination)))
            throw new InvalidOperationException("Webhook destination is unavailable for this scope.");

        lock (_gate)
        {
            if (_endpoints.Values.Any(endpoint => endpoint.Registration.Scope == scope && endpoint.Registration.Destination == destination))
                throw new InvalidOperationException("A registration already exists for this scoped destination.");

            RequireUnusedKey(signingKeyId);
            var registration = new CustomerWebhookRegistration(Guid.NewGuid(), scope, destination, signingKeyId);
            _endpoints.Add(registration.Id, new Endpoint(registration, null, null));
            _assignedKeys.Add(signingKeyId);
            return registration;
        }
    }

    public CustomerWebhookRegistration Rotate(Scope scope, Guid endpointId, Guid newSigningKeyId)
    {
        lock (_gate)
        {
            var endpoint = Find(scope, endpointId);
            var now = _clock.GetUtcNow();
            if (endpoint.PreviousKeyExpiresAt > now)
                throw new InvalidOperationException("The previous signing key is still in its rotation window.");

            RequireUnusedKey(newSigningKeyId);
            var expiresAt = now.Add(WebhookSigningOptions.DefaultMaxReplayAge);
            var registration = endpoint.Registration with { SigningKeyId = newSigningKeyId };
            _endpoints[endpointId] = new Endpoint(registration, endpoint.Registration.SigningKeyId, expiresAt);
            _assignedKeys.Add(newSigningKeyId);
            return registration;
        }
    }

    public IReadOnlyList<Guid> GetVerificationKeyIds(Scope scope, Guid endpointId)
    {
        lock (_gate)
        {
            var endpoint = Find(scope, endpointId);
            return endpoint.PreviousKeyExpiresAt > _clock.GetUtcNow() && endpoint.PreviousKeyId is Guid previous
                ? new[] { endpoint.Registration.SigningKeyId, previous }
                : new[] { endpoint.Registration.SigningKeyId };
        }
    }

    public WebhookReplayDecision ReserveReplay(Scope scope, Guid endpointId, CustomerWebhookReplay replay)
    {
        ArgumentNullException.ThrowIfNull(replay);
        lock (_gate)
        {
            Find(scope, endpointId);
            if (replay.Scope != scope || replay.EndpointId != endpointId || replay.DeliveryId == Guid.Empty
                || replay.DeadLetteredAt == default || !Enum.IsDefined(replay.DeadLetterReason))
                return new WebhookReplayDecision(false, "Replay requires a dead-letter delivery for this endpoint and scope.", null);

            var now = _clock.GetUtcNow();
            var expiresAt = replay.ExpiresAt;
            var maxWindow = WebhookRetryOptions.Default.ReplayWindow;
            if (expiresAt is DateTimeOffset expires && expires - replay.DeadLetteredAt > maxWindow)
                expiresAt = replay.DeadLetteredAt.Add(maxWindow);

            var decision = WebhookDeliveryPolicy.EvaluateReplay(
                replay.DeadLetterReason, replay.DeadLetteredAt, expiresAt, replay.Authorization, now);
            if (!decision.IsAllowed)
                return decision;

            foreach (var expired in _replays.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray())
                _replays.Remove(expired);

            if (!_replays.TryAdd((endpointId, replay.DeliveryId), decision.ReplayExpiresAt!.Value))
                return new WebhookReplayDecision(false, "Replay already reserved for this delivery.", null);

            return decision;
        }
    }

    private Endpoint Find(Scope scope, Guid id)
    {
        RequireScope(scope);
        if (!_endpoints.TryGetValue(id, out var endpoint) || endpoint.Registration.Scope != scope)
            throw new KeyNotFoundException("Webhook endpoint was not found in this scope.");

        return endpoint;
    }

    private void RequireUnusedKey(Guid keyId)
    {
        if (keyId == Guid.Empty || _assignedKeys.Contains(keyId))
            throw new ArgumentException("Webhook key identifier must be new and non-empty.", nameof(keyId));
    }

    private static bool IsHttpsDestination(Uri? destination)
    {
        if (destination is not { IsAbsoluteUri: true, HostNameType: UriHostNameType.Dns, IsLoopback: false })
            return false;

        var host = destination.IdnHost.TrimEnd('.').ToLowerInvariant();
        return host.Contains('.', StringComparison.Ordinal)
            && !host.EndsWith(".localhost", StringComparison.Ordinal)
            && !host.EndsWith(".local", StringComparison.Ordinal)
            && !host.EndsWith(".internal", StringComparison.Ordinal)
            && WebhookDeliveryPolicy.TryValidateDestinationUri(destination, new HashSet<string> { host }, null, out _);
    }

    private static void RequireScope(Scope scope)
    {
        if (scope == default)
            throw new ArgumentException("Customer webhooks require a tenant, app and stream scope.", nameof(scope));
    }

    private sealed record Endpoint(CustomerWebhookRegistration Registration, Guid? PreviousKeyId, DateTimeOffset? PreviousKeyExpiresAt);
}
