using System;
using System.Text.RegularExpressions;

namespace Mailer.Transport.Ses;

/// <summary>
/// Runtime posture used when constructing real SES client options. The adapter-local enum
/// keeps the adapter free of a reference to Mailer.Infrastructure (ADR-001); composition
/// roots map their runtime mode onto this value before building a real client.
/// </summary>
public enum SesRuntimeMode
{
    Local,
    Remote,
}

/// <summary>
/// Provider options for the SES v2 adapter.
///
/// The type carries no credential material: the adapter resolves AWS credentials through the
/// SDK default chain (environment, shared configuration, workload identity), so a secret
/// cannot be smuggled through options. Construction is validated and fail-closed:
/// <see cref="Create"/> is the only public way to obtain an instance, and in Local/test
/// runtime it refuses to describe a real client at all, because a region or endpoint is
/// exactly what configures one. Local/test callers must inject the provider-neutral mock seam
/// (<see cref="ISesSubmitClient"/>, implemented by <c>MockSesSubmitClient</c>) instead.
/// </summary>
public sealed record SesClientOptions
{
    /// <summary>Upper bound for an AWS region name; longer values are typos or injection attempts.</summary>
    public const int MaxRegionLength = 64;

    /// <summary>Upper bound for a custom service URL.</summary>
    public const int MaxServiceUrlLength = 2048;

    private static readonly Regex RegionPattern = new(
        "^[a-z]{2,}(?:-[a-z0-9]+)*-[0-9]+$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>AWS region the SDK client targets; never a credential and never an endpoint.</summary>
    public string Region { get; }

    /// <summary>Optional custom service URL; null means the SDK default endpoint for the region.</summary>
    public string? ServiceUrl { get; }

    private SesClientOptions(string region, string? serviceUrl)
    {
        Region = region;
        ServiceUrl = serviceUrl;
    }

    /// <summary>
    /// Builds options for a real SES client or refuses them.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The runtime mode is unsupported.</exception>
    /// <exception cref="InvalidOperationException">
    /// The runtime is Local/test: real SES options are rejected so a local run cannot silently
    /// construct a real client; use the injected mock seam.
    /// </exception>
    /// <exception cref="ArgumentException">The region or service URL is malformed.</exception>
    public static SesClientOptions Create(SesRuntimeMode mode, string region, string? serviceUrl = null)
    {
        if (mode != SesRuntimeMode.Local && mode != SesRuntimeMode.Remote)
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported SES runtime mode.");
        }

        if (mode == SesRuntimeMode.Local)
        {
            throw new InvalidOperationException(
                "Local/test runtimes must not construct real SES client options: a region or "
                + "endpoint configures a real client. Inject the provider-neutral mock seam "
                + "(ISesSubmitClient / MockSesSubmitClient) instead.");
        }

        return new SesClientOptions(ValidateRegion(region), ValidateServiceUrl(serviceUrl));
    }

    private static string ValidateRegion(string? region)
    {
        if (string.IsNullOrWhiteSpace(region))
        {
            throw new ArgumentException("Region is required for a real SES client.", nameof(region));
        }

        if (region.Length > MaxRegionLength)
        {
            throw new ArgumentException($"Region must be at most {MaxRegionLength} characters.", nameof(region));
        }

        if (!RegionPattern.IsMatch(region))
        {
            throw new ArgumentException(
                $"Region '{region}' is not an AWS region name (expected lowercase AWS regions such as 'us-east-1').",
                nameof(region));
        }

        return region;
    }

    private static string? ValidateServiceUrl(string? serviceUrl)
    {
        if (string.IsNullOrWhiteSpace(serviceUrl))
        {
            return null;
        }

        if (serviceUrl.Length > MaxServiceUrlLength)
        {
            throw new ArgumentException(
                $"ServiceUrl must be at most {MaxServiceUrlLength} characters.",
                nameof(serviceUrl));
        }

        if (!Uri.TryCreate(serviceUrl, UriKind.Absolute, out Uri? uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("ServiceUrl must be an absolute https URL.", nameof(serviceUrl));
        }

        if (uri.UserInfo.Length > 0)
        {
            throw new ArgumentException("ServiceUrl must not contain credentials.", nameof(serviceUrl));
        }

        if (uri.Host.Length == 0)
        {
            throw new ArgumentException("ServiceUrl must include a host.", nameof(serviceUrl));
        }

        return serviceUrl;
    }
}