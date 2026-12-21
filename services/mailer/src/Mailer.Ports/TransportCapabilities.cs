using System;

namespace Mailer.Ports;

/// <summary>
/// Deny-by-default decisions over a transport capability report. An adapter reports every
/// capability it owns, including unsupported and unknown ones; a consumer must treat
/// Unsupported and Unknown as "do not use this path" and an undeclared name as not support.
/// </summary>
public static class TransportCapabilityDecision
{
    /// <summary>
    /// True only when the report declares "submit" as Supported. Unsupported, Unknown and
    /// undeclared submissions all return false, so an unsafe path can never be selected by
    /// accident. Throws for a malformed report rather than guessing.
    /// </summary>
    public static bool CanSubmit(TransportCapabilities report)
    {
        ArgumentNullException.ThrowIfNull(report);

        TransportCapabilities.Invariants.Validate(report);

        return Find(report, TransportCapabilities.KnownCapabilityNames.Submit)
            is { State: TransportCapabilityState.Supported };
    }

    /// <summary>
    /// True only when the named capability is explicitly Supported. Unknown capability names
    /// and Unknown/Unsupported states return false; the report itself must be valid.
    /// </summary>
    public static bool CanUse(TransportCapabilities report, string capabilityName)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(capabilityName);

        TransportCapabilities.Invariants.Validate(report);

        return Find(report, capabilityName) is { State: TransportCapabilityState.Supported };
    }

    /// <summary>
    /// Exact, ordinal lookup. Null means the capability was not declared; callers must treat
    /// null as Unsupported (deny by default) rather than assume support.
    /// </summary>
    public static TransportCapability? Find(TransportCapabilities report, string name)
    {
        ArgumentNullException.ThrowIfNull(report);

        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return report.Find(name);
    }
}