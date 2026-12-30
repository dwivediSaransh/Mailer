using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Billing;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

public sealed record BillingInvoiceRequest(Guid Id, Scope Scope, DateTimeOffset From, DateTimeOffset To,
    int Units, long GrossMicros, DateTimeOffset RecordedAt, IReadOnlyCollection<UsageCharge> Charges);

public sealed record BillingInvoiceSummary(int Units, long GrossMicros, long RefundedMicros)
{
    public long NetMicros => GrossMicros - RefundedMicros;
}

public sealed record BillingRefund(Guid Id, Guid InvoiceId, Scope Scope, long AmountMicros,
    string Actor, string Reason, DateTimeOffset RecordedAt);

public enum BillingRefundStatus
{
    Recorded,
    AlreadyRecorded,
    Rejected
}

/// <summary>Persists local reconciled invoices and audited credits. This store has no payment gateway.</summary>
public sealed class BillingStore(MailerDbContext context)
{
    public async Task<bool> RecordInvoiceAsync(BillingInvoiceRequest invoice, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(invoice.Charges);
        if (invoice.Id == Guid.Empty || invoice.Scope == default || invoice.From == default || invoice.From >= invoice.To
            || invoice.From.Offset != TimeSpan.Zero || invoice.To.Offset != TimeSpan.Zero || invoice.RecordedAt == default
            || invoice.GrossMicros < 0 || invoice.Units != invoice.Charges.Count)
            return false;

        const string sql = """
            WITH requested AS (
                SELECT * FROM unnest(@facts::uuid[], @sources::text[], @events::text[], @recipients::text[],
                    @digests::text[], @times::timestamptz[], @versions::text[], @rates::bigint[])
                    AS input(usage_fact_id, source_namespace, source_event_id, recipient_key, payload_digest,
                        occurred_at, price_version, unit_micros)
            ), billable AS (
                SELECT requested.usage_fact_id, requested.price_version, requested.unit_micros
                FROM requested JOIN mailer_usage_facts AS fact ON fact.id = requested.usage_fact_id
                WHERE fact.tenant_id = @tenant AND fact.app_id = @app AND fact.stream_id = @stream
                  AND fact.category = 'accepted' AND fact.occurred_at >= @start AND fact.occurred_at < @stop
                  AND fact.source_namespace = requested.source_namespace AND fact.source_event_id = requested.source_event_id
                  AND fact.recipient_key = requested.recipient_key AND fact.payload_digest = requested.payload_digest
                  AND fact.occurred_at = requested.occurred_at
            ), verified AS (
                SELECT count(*) AS units, coalesce(sum(unit_micros), 0) AS gross FROM billable
                HAVING count(DISTINCT usage_fact_id) = @units AND count(*) = @units
                   AND coalesce(sum(unit_micros), 0) = @gross
                   AND NOT EXISTS(SELECT 1 FROM billable GROUP BY price_version HAVING min(unit_micros) <> max(unit_micros))
            ), created AS (
                INSERT INTO mailer_billing_invoices
                    (id, tenant_id, app_id, stream_id, window_start, window_end, billed_units, gross_micros, recorded_at)
                SELECT @id, @tenant, @app, @stream, @start, @stop, units::integer, gross::bigint, @recorded FROM verified
                ON CONFLICT DO NOTHING RETURNING id
            ), lines AS (
                INSERT INTO mailer_billing_invoice_lines (invoice_id, usage_fact_id, price_version, unit_micros)
                SELECT created.id, billable.usage_fact_id, billable.price_version, billable.unit_micros FROM created CROSS JOIN billable
                RETURNING usage_fact_id
            )
            SELECT EXISTS(SELECT 1 FROM created);
            """;

        var charges = invoice.Charges.ToArray();
        if (charges.Any(charge => charge is null || charge.Usage.Scope != invoice.Scope || charge.Usage.Category != UsageCategory.Accepted
                || charge.Price.Version.Length > 128 || charge.Price.Version.Any(char.IsControl)))
            return false;

        await using var database = NewConnection();
        await database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = ScopedCommand(database, sql, invoice.Scope, invoice.Id);
        command.Parameters.AddWithValue("facts", charges.Select(charge => charge.Usage.Id).ToArray());
        command.Parameters.AddWithValue("sources", charges.Select(charge => charge.Usage.SourceNamespace).ToArray());
        command.Parameters.AddWithValue("events", charges.Select(charge => charge.Usage.SourceEventId).ToArray());
        command.Parameters.AddWithValue("recipients", charges.Select(charge => charge.Usage.RecipientKey).ToArray());
        command.Parameters.AddWithValue("digests", charges.Select(charge => charge.Usage.PayloadDigest).ToArray());
        command.Parameters.AddWithValue("times", charges.Select(charge => charge.Usage.OccurredAt.ToUniversalTime()).ToArray());
        command.Parameters.AddWithValue("versions", charges.Select(charge => charge.Price.Version).ToArray());
        command.Parameters.AddWithValue("rates", charges.Select(charge => charge.Price.UnitPriceMicros).ToArray());
        command.Parameters.AddWithValue("start", invoice.From);
        command.Parameters.AddWithValue("stop", invoice.To);
        command.Parameters.AddWithValue("units", invoice.Units);
        command.Parameters.AddWithValue("gross", invoice.GrossMicros);
        command.Parameters.AddWithValue("recorded", invoice.RecordedAt.ToUniversalTime());
        try
        {
            return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation)
        {
            return false;
        }
    }

    public async Task<BillingRefundStatus> RecordRefundAsync(BillingRefund refund, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(refund);
        if (refund.Id == Guid.Empty || refund.InvoiceId == Guid.Empty || refund.Scope == default || refund.AmountMicros <= 0
            || refund.RecordedAt == default || !ValidAuditText(refund.Actor, 128) || !ValidAuditText(refund.Reason, 512))
            return BillingRefundStatus.Rejected;

        await using var database = NewConnection();
        await database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await using var invoice = ScopedCommand(database, """
            SELECT gross_micros FROM mailer_billing_invoices
            WHERE id = @id AND tenant_id = @tenant AND app_id = @app AND stream_id = @stream FOR UPDATE;
            """, refund.Scope, refund.InvoiceId, transaction);
        if (await invoice.ExecuteScalarAsync(ct).ConfigureAwait(false) is not long gross)
            return BillingRefundStatus.Rejected;

        // The invoice lock serializes refunds. The following read takes a fresh statement snapshot.
        await using var refunds = new NpgsqlCommand("""
            SELECT (SELECT amount_micros FROM mailer_billing_refunds WHERE id = @refund AND invoice_id = @invoice),
                   (SELECT actor FROM mailer_billing_refunds WHERE id = @refund AND invoice_id = @invoice),
                   (SELECT reason FROM mailer_billing_refunds WHERE id = @refund AND invoice_id = @invoice),
                   coalesce(sum(amount_micros), 0)::bigint
            FROM mailer_billing_refunds WHERE invoice_id = @invoice;
            """, database, transaction);
        refunds.Parameters.AddWithValue("refund", refund.Id);
        refunds.Parameters.AddWithValue("invoice", refund.InvoiceId);
        await using (var reader = await refunds.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);
            if (!reader.IsDBNull(0))
                return reader.GetInt64(0) == refund.AmountMicros && reader.GetString(1) == refund.Actor && reader.GetString(2) == refund.Reason
                    ? BillingRefundStatus.AlreadyRecorded : BillingRefundStatus.Rejected;
            if (refund.AmountMicros > gross - reader.GetInt64(3))
                return BillingRefundStatus.Rejected;
        }

        await using var write = new NpgsqlCommand("""
            INSERT INTO mailer_billing_refunds (id, invoice_id, amount_micros, actor, reason, recorded_at)
            VALUES (@refund, @invoice, @amount, @actor, @reason, @recorded) ON CONFLICT DO NOTHING;
            """, database, transaction);
        write.Parameters.AddWithValue("refund", refund.Id);
        write.Parameters.AddWithValue("invoice", refund.InvoiceId);
        write.Parameters.AddWithValue("amount", refund.AmountMicros);
        write.Parameters.AddWithValue("actor", refund.Actor);
        write.Parameters.AddWithValue("reason", refund.Reason);
        write.Parameters.AddWithValue("recorded", refund.RecordedAt.ToUniversalTime());
        if (await write.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            return BillingRefundStatus.Rejected;

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return BillingRefundStatus.Recorded;
    }

    public async Task<BillingInvoiceSummary?> GetInvoiceAsync(Scope scope, Guid id, CancellationToken ct = default)
    {
        if (scope == default || id == Guid.Empty)
            return null;

        await using var database = NewConnection();
        await database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = ScopedCommand(database, """
            SELECT billed_units, gross_micros,
                   (SELECT coalesce(sum(amount_micros), 0)::bigint FROM mailer_billing_refunds WHERE invoice_id = @id)
            FROM mailer_billing_invoices WHERE id = @id AND tenant_id = @tenant AND app_id = @app AND stream_id = @stream;
            """, scope, id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new BillingInvoiceSummary(reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2)) : null;
    }

    private NpgsqlConnection NewConnection() => new(context.Database.GetConnectionString());

    private static NpgsqlCommand ScopedCommand(NpgsqlConnection database, string sql, Scope scope, Guid id,
        NpgsqlTransaction? transaction = null)
    {
        var command = new NpgsqlCommand(sql, database, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", scope.Tenant.Value);
        command.Parameters.AddWithValue("app", scope.App.Value);
        command.Parameters.AddWithValue("stream", scope.Stream.Value);
        return command;
    }

    private static bool ValidAuditText(string? value, int max) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= max && value == value.Trim() && !value.Any(char.IsControl);
}
