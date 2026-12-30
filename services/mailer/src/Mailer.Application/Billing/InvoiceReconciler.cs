using System;
using System.Collections.Generic;
using Mailer.Domain.Billing;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;

namespace Mailer.Application.Billing;

public enum InvoiceReconciliationStatus
{
    Matched,
    Mismatch,
    InvalidCharge,
    ConflictingCharge,
    AmountOverflow
}

public sealed record InvoiceReconciliation(InvoiceReconciliationStatus Status, int Units, long GrossMicros,
    IReadOnlyList<UsageCharge> Charges)
{
    public bool IsMatched => Status == InvoiceReconciliationStatus.Matched;
}

/// <summary>Reconciles a recipient-based invoice against measured charges and their pinned prices.</summary>
public static class InvoiceReconciler
{
    public static InvoiceReconciliation Compare(Scope scope, DateTimeOffset from, DateTimeOffset to,
        int expectedUnits, long expectedGrossMicros, IReadOnlyCollection<UsageCharge> charges)
    {
        ArgumentNullException.ThrowIfNull(charges);
        if (scope == default || from == default || from.Offset != TimeSpan.Zero || to.Offset != TimeSpan.Zero || from >= to)
            throw new ArgumentException("Reconciliation requires an exact scope and a bounded UTC window.");

        ArgumentOutOfRangeException.ThrowIfNegative(expectedUnits);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedGrossMicros);

        var unique = new Dictionary<(string Namespace, string EventId, string Recipient), UsageCharge>();
        var prices = new Dictionary<string, long>(StringComparer.Ordinal);
        long gross = 0;
        foreach (var charge in charges)
        {
            if (charge is null || charge.Usage.Scope != scope || charge.Usage.Category != UsageCategory.Accepted
                || charge.Usage.OccurredAt < from || charge.Usage.OccurredAt >= to)
                return Reject(InvoiceReconciliationStatus.InvalidCharge);

            var usage = charge.Usage;
            var identity = (usage.SourceNamespace, usage.SourceEventId, usage.RecipientKey);
            if (unique.TryGetValue(identity, out var previous))
            {
                if (previous.Price != charge.Price || previous.Usage.PayloadDigest != usage.PayloadDigest)
                    return Reject(InvoiceReconciliationStatus.ConflictingCharge);

                continue;
            }

            var price = charge.Price;
            if (prices.TryGetValue(price.Version, out long rate) && rate != price.UnitPriceMicros)
                return Reject(InvoiceReconciliationStatus.ConflictingCharge);
            if (price.UnitPriceMicros > long.MaxValue - gross)
                return Reject(InvoiceReconciliationStatus.AmountOverflow);

            unique.Add(identity, charge);
            prices[price.Version] = price.UnitPriceMicros;
            gross += price.UnitPriceMicros;
        }

        var status = unique.Count == expectedUnits && gross == expectedGrossMicros
            ? InvoiceReconciliationStatus.Matched
            : InvoiceReconciliationStatus.Mismatch;
        return new InvoiceReconciliation(status, unique.Count, gross,
            new List<UsageCharge>(unique.Values).AsReadOnly());
    }

    private static InvoiceReconciliation Reject(InvoiceReconciliationStatus status) =>
        new(status, 0, 0, Array.Empty<UsageCharge>());
}
