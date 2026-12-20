using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Persistence row for the latest dispatch of one recipient: the owning message, the recipient,
/// the message recipient sequence, the normalized attempt status, the dispatch identifier that
/// determined the projection and the dispatch timestamp. The row carries no address, provider
/// value, transport receipt or diagnostic text; the reader returns identifiers, state and time
/// only.
/// </summary>
public sealed record MessageStatusRow(
    Guid MessageId,
    Guid RecipientId,
    int Sequence,
    SendAttemptStatus Status,
    Guid LastAttemptId,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Persistence result of one scoped status read: the message id and one row per recipient. A
/// <see langword="null"/> result means the message is not present in the requested tenant/app
/// scope (foreign or missing).
/// </summary>
public sealed record MessageStatusResult(Guid MessageId, IReadOnlyList<MessageStatusRow> Recipients);

/// <summary>
/// Scoped read of a message's per-recipient status from the intake schema. For every recipient
/// the latest dispatch is selected with <code>DISTINCT ON</code> ordered by creation and dispatch
/// id, so a later retry never masks an earlier outcome and an ambiguous dispatch stays
/// <see cref="SendAttemptStatus.Unknown"/>. The message is resolved only inside the supplied
/// tenant/app scope, so a foreign id returns not found. The read is bounded by
/// <see cref="Message.MaxRecipients"/> and fails closed instead of truncating when stored data
/// violates that domain cap. Addresses and provider identifiers are never selected or returned.
/// </summary>
public sealed class MessageStatusReader
{
    /// <summary>
    /// The maximum recipients the reader will return, equal to the domain's per-message cap.
    /// </summary>
    public const int BoundedRecipientCount = Message.MaxRecipients;

    private const string LatestAttemptPerRecipientSql = """
        SELECT DISTINCT ON (o.recipient_id)
            o.message_id,
            o.recipient_id,
            r.sequence,
            o.state,
            o.id,
            o.created_at
        FROM mailer_outbox o
        JOIN mailer_messages m ON m.id = o.message_id
        JOIN mailer_recipients r ON r.message_id = o.message_id AND r.id = o.recipient_id
        WHERE o.message_id = @messageId
          AND m.tenant_id = @tenantId
          AND m.app_id = @appId
        ORDER BY o.recipient_id, r.sequence, o.created_at DESC, o.id DESC
        LIMIT @boundedRecipients + 1
        """;

    private readonly MailerDbContext _context;

    /// <summary>
    /// Creates the reader over the supplied context. The context is not owned by the reader.
    /// </summary>
    /// <param name="context">The persistence context.</param>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    public MessageStatusReader(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Reads the latest dispatch status per recipient of one message inside the supplied
    /// tenant/app scope. Returns <see langword="null"/> when the message is not present in that
    /// scope. Throws <see cref="ArgumentException"/> for default ids and
    /// <see cref="InvalidOperationException"/> when stored recipients exceed the domain cap
    /// (no truncated list is returned). Database failures propagate without wrapping or adding
    /// raw diagnostic text to a result.
    /// </summary>
    /// <param name="messageId">The persisted message identifier.</param>
    /// <param name="tenant">The tenant scope the caller is authorized for.</param>
    /// <param name="app">The application scope within that tenant.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The per-recipient projections, or <see langword="null"/> when not found in scope.</returns>
    public async Task<MessageStatusResult?> ReadAsync(
        Guid messageId,
        TenantId tenant,
        AppId app,
        CancellationToken cancellationToken = default)
    {
        if (messageId == Guid.Empty)
        {
            throw new ArgumentException(
                "A status read requires a non-empty message identifier.",
                nameof(messageId));
        }

        if (tenant == default)
        {
            throw new ArgumentException(
                "A status read requires a non-default tenant.",
                nameof(tenant));
        }

        if (app == default)
        {
            throw new ArgumentException(
                "A status read requires a non-default application.",
                nameof(app));
        }

        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var connection = _context.Database.GetDbConnection();
        await using var command = new NpgsqlCommand(LatestAttemptPerRecipientSql, (NpgsqlConnection)connection);
        command.Parameters.AddWithValue("messageId", messageId);
        command.Parameters.AddWithValue("tenantId", tenant.Value);
        command.Parameters.AddWithValue("appId", app.Value);
        command.Parameters.AddWithValue("boundedRecipients", BoundedRecipientCount);

        var rows = new List<MessageStatusRow>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new MessageStatusRow(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetInt32(2),
                    Map((OutboxState)reader.GetInt32(3)),
                    reader.GetGuid(4),
                    reader.GetFieldValue<DateTimeOffset>(5)));
            }
        }

        if (rows.Count == 0)
        {
            return null;
        }

        if (rows.Count > BoundedRecipientCount)
        {
            throw new InvalidOperationException(
                "The message has more recipients than the bounded maximum; refusing to return a truncated status list.");
        }

        return new MessageStatusResult(
            messageId,
            rows.OrderBy(row => row.Sequence).ThenBy(row => row.RecipientId).ToList());
    }

    private static SendAttemptStatus Map(OutboxState state) => state switch
    {
        OutboxState.Pending => SendAttemptStatus.Queued,
        OutboxState.InProgress => SendAttemptStatus.Leased,
        OutboxState.Sent => SendAttemptStatus.AcceptedByTransport,
        OutboxState.Failed => SendAttemptStatus.NotAcceptedTransient,
        OutboxState.Unknown => SendAttemptStatus.Unknown,
        _ => throw new ArgumentOutOfRangeException(
            nameof(state),
            state,
            "Unknown dispatch state.")
    };
}