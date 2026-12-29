using System;
using System.Collections.Generic;
using System.Threading;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;

namespace Mailer.Domain.Billing;

public enum ChargeDecision
{
    Applied,
    Duplicate,
    Conflict,
    NotBillable,
    CapExceeded
}

public sealed class UsageCharge
{
    public UsageFact Usage { get; }
    public PriceVersion Price { get; }

    internal UsageCharge(UsageFact usage, PriceVersion price)
    {
        Usage = usage;
        Price = price;
    }
}

/// <summary>
/// One local overage window for a single tenant, app and stream. The caller supplies
/// usage beyond the included allowance. Only Applied increases the total.
/// </summary>
public sealed class OverageMeter
{
    private readonly Scope _scope;
    private readonly long _capMicros;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, long> _rates = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Source, string Event, string Recipient), UsageCharge> _charges = new();
    private long _totalMicros;

    public long TotalMicros
    {
        get { lock (_gate) { return _totalMicros; } }
    }

    public OverageMeter(Scope scope, long capMicros)
    {
        if (scope == default)
        {
            throw new ArgumentException("A meter requires a tenancy scope.", nameof(scope));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(capMicros);
        _scope = scope;
        _capMicros = capMicros;
    }

    public (ChargeDecision Decision, UsageCharge? Charge) Apply(UsageFact usage, PriceVersion price)
    {
        ArgumentNullException.ThrowIfNull(usage);
        ArgumentNullException.ThrowIfNull(price);
        if (usage.Scope != _scope)
        {
            throw new ArgumentException("Usage belongs to a different metering scope.", nameof(usage));
        }

        // Match the recipient ledger's natural key even when a retry has a new row ID.
        var key = (usage.SourceNamespace, usage.SourceEventId, usage.RecipientKey);
        lock (_gate)
        {
            if (_rates.TryGetValue(price.Version, out long rate) && rate != price.UnitPriceMicros)
            {
                return (ChargeDecision.Conflict, null);
            }

            if (_charges.TryGetValue(key, out var prior))
            {
                return prior.Usage.Category == usage.Category && prior.Usage.PayloadDigest == usage.PayloadDigest
                    ? (ChargeDecision.Duplicate, prior)
                    : (ChargeDecision.Conflict, null);
            }

            if (usage.Category != UsageCategory.Accepted)
            {
                return (ChargeDecision.NotBillable, null);
            }

            if (price.UnitPriceMicros > _capMicros - _totalMicros)
            {
                return (ChargeDecision.CapExceeded, null);
            }

            var charge = new UsageCharge(usage, price);
            _rates[price.Version] = price.UnitPriceMicros;
            _charges.Add(key, charge);
            _totalMicros += price.UnitPriceMicros;
            return (ChargeDecision.Applied, charge);
        }
    }
}
