using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Status;

/// <summary>
/// One scoped status read: a message id together with the tenant/app scope the caller is
/// authorized for. The message id is opaque; the scope is mandatory so a foreign message can
/// never be resolved. The query is immutable and validated before the store is called.
/// </summary>
public sealed record MessageStatusQuery(Guid MessageId, TenantId Tenant, AppId App)
{
    /// <summary>
    /// Creates a query, rejecting the default message id and default (empty) tenant/app ids.
    /// </summary>
    /// <param name="messageId">The persisted message identifier.</param>
    /// <param name="tenant">The tenant scope the caller is authorized for.</param>
    /// <param name="app">The application scope within that tenant.</param>
    /// <returns>The validated query.</returns>
    /// <exception cref="ArgumentException">Any id is default or empty.</exception>
    public static MessageStatusQuery Create(Guid messageId, TenantId tenant, AppId app)
    {
        if (messageId == Guid.Empty)
        {
            throw new ArgumentException(
                "A status query requires a non-empty message identifier.",
                nameof(messageId));
        }

        if (tenant == default)
        {
            throw new ArgumentException(
                "A status query requires a non-default tenant.",
                nameof(tenant));
        }

        if (app == default)
        {
            throw new ArgumentException(
                "A status query requires a non-default application.",
                nameof(app));
        }

        return new MessageStatusQuery(messageId, tenant, app);
    }
}

/// <summary>
/// Scoped read of one message's per-recipient status. The result carries one projection per
/// recipient, ordered by the message's recipient sequence, with no addresses, provider values,
/// transport receipts or diagnostics. A status is the latest dispatch outcome per recipient;
/// <see cref="SendAttemptStatus.AcceptedByTransport"/> is transport acceptance only, never inbox
/// delivery, and <see cref="SendAttemptStatus.Unknown"/> stays distinct from every known outcome.
/// </summary>
public sealed record MessageStatus(Guid MessageId, IReadOnlyList<RecipientStatus> Recipients);

/// <summary>
/// Persistence-independent contract for reading a message's per-recipient status. Implementations
/// must resolve the message only inside the supplied tenant/app scope and report a foreign or
/// missing message as not found rather than as an error.
/// </summary>
public interface IMessageStatusReader
{
    /// <summary>
    /// Reads the current status of one message inside the caller's tenant/app scope.
    /// </summary>
    /// <param name="query">The validated message id and scope.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// One projection per recipient in recipient-sequence order, or <see langword="null"/> when the
    /// message is not present in that scope (a foreign id is indistinguishable from a missing one).
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="query"/> was not validated.</exception>
    Task<MessageStatus?> ReadAsync(
        MessageStatusQuery query,
        CancellationToken cancellationToken = default);
}