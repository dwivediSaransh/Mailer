using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Infrastructure;
using Mailer.Ports;
using Microsoft.EntityFrameworkCore;
using Postgres = Mailer.Persistence.PostgreSql;

namespace Mailer.Worker.Hosting;

/// <summary>Approved headers for one immutable route and transactional template version.</summary>
public sealed record PinnedTransactionalHeaders
{
    public required Scope Scope { get; init; }
    public required Guid SenderId { get; init; }
    public required RouteVersionId RouteVersion { get; init; }
    public required string RouteOptionsRef { get; init; }
    public required string TemplateId { get; init; }
    public required int TemplateVersion { get; init; }
    public required string TemplateContentHash { get; init; }
    public required UnsubscribeMailClass MailClass { get; init; }
    public required string From { get; init; }
    public required string EnvelopeFrom { get; init; }
    public string? ReplyTo { get; init; }
    public required string Subject { get; init; }
    public required string MessageIdDomain { get; init; }

    public override string ToString() => nameof(PinnedTransactionalHeaders);
}

/// <summary>Builds the snapshot for one leased dispatch. Final admission belongs to DispatchWorker.</summary>
public sealed class PinnedAttemptSnapshotStore(
    IDbContextFactory<Postgres.MailerDbContext> contexts,
    PinnedDispatchPayloadReader payloads,
    DispatchLease lease,
    Scope scope,
    PinnedTransactionalHeaders headers,
    int attemptNumber,
    DateTimeOffset retryExpiresAt,
    TimeProvider clock) : IAttemptSnapshotStore
{
    private readonly IDbContextFactory<Postgres.MailerDbContext> _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
    private readonly PinnedDispatchPayloadReader _payloads = payloads ?? throw new ArgumentNullException(nameof(payloads));
    private readonly DispatchLease _lease = lease ?? throw new ArgumentNullException(nameof(lease));
    private readonly PinnedTransactionalHeaders _headers = headers ?? throw new ArgumentNullException(nameof(headers));
    private readonly TimeProvider _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    public async Task<AttemptSnapshot?> LoadAsync(Guid attemptId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DateTimeOffset now = _clock.GetUtcNow();
        if (attemptId == Guid.Empty || !Guid.TryParseExact(_lease.AttemptId, "N", out var logicalAttemptId)
            || attemptId != logicalAttemptId || _lease.ExpiresAt <= now || attemptNumber <= 0
            || retryExpiresAt <= now || scope == default || _headers.Scope != scope
            || _headers.MailClass != UnsubscribeMailClass.Transactional
            || string.IsNullOrWhiteSpace(_headers.Subject)
            || Uri.CheckHostName(_headers.MessageIdDomain) != UriHostNameType.Dns)
        {
            return null;
        }

        PinnedDispatchPayload? payload = await _payloads.ReadAsync(_lease, scope, now, cancellationToken).ConfigureAwait(false);
        if (payload is null || payload.Dispatch.DispatchId != attemptId
            || payload.Dispatch.RouteVersion != _headers.RouteVersion || payload.Dispatch.SenderId != _headers.SenderId
            || !string.Equals(payload.Render.TemplateId, _headers.TemplateId, StringComparison.Ordinal)
            || payload.Render.TemplateVersion != _headers.TemplateVersion
            || !string.Equals(payload.Render.TemplateContentHash, _headers.TemplateContentHash, StringComparison.Ordinal)
            || retryExpiresAt > payload.Dispatch.ExpiresAt)
        {
            return null;
        }

        var dispatch = payload.Dispatch;
        RouteVersion? route;
        await using (var context = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            route = await new Postgres.RouteVersionStore(context)
                .FindUsableAsync(scope, dispatch.SenderId, dispatch.RouteVersion, cancellationToken).ConfigureAwait(false);
        }

        if (route is null || !string.Equals(route.OptionsRef, _headers.RouteOptionsRef, StringComparison.Ordinal))
        {
            return null;
        }

        ComposedMime mime;
        try
        {
            mime = new MimeComposer().Compose(new MimeComposerRequest
            {
                From = _headers.From,
                EnvelopeFrom = _headers.EnvelopeFrom,
                ReplyTo = _headers.ReplyTo,
                To = dispatch.RecipientAddress,
                Subject = _headers.Subject,
                MessageId = $"{dispatch.MessageId:N}.{dispatch.RecipientId:N}@{_headers.MessageIdDomain}",
                Date = dispatch.CreatedAt,
                PlainText = payload.Render.PlainText,
                HtmlText = payload.Render.Html,
            });
        }
        catch (ArgumentException)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var expiresAt = dispatch.ExpiresAt < _lease.ExpiresAt ? dispatch.ExpiresAt : _lease.ExpiresAt;
        var finishedAt = _clock.GetUtcNow();
        if (mime.ByteLength > route.Limits.MaxPayloadBytes || expiresAt <= finishedAt || retryExpiresAt <= finishedAt)
        {
            return null;
        }

        return new AttemptSnapshot(
            attemptId, scope.Tenant.Value, dispatch.MessageId.ToString("N"), dispatch.SenderId.ToString("N"),
            dispatch.RecipientId.ToString("N"), dispatch.RecipientAddress, $"frozen-render:{dispatch.MessageId:N}",
            mime.ContentHash, mime.Bytes, expiresAt, route, scope, attemptNumber, retryExpiresAt);
    }
}
