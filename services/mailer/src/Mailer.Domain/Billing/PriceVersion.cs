using System;

namespace Mailer.Domain.Billing;

/// <summary>Immutable rate per accepted recipient, in millionths of the meter's currency.</summary>
public sealed record PriceVersion
{
    public string Version { get; }
    public long UnitPriceMicros { get; }

    public PriceVersion(string version, long unitPriceMicros)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (version != version.Trim())
        {
            throw new ArgumentException("Price version must not have surrounding whitespace.", nameof(version));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(unitPriceMicros);
        Version = version;
        UnitPriceMicros = unitPriceMicros;
    }
}
