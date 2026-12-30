using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Webhooks;
using Mailer.Contracts;

namespace Mailer.Infrastructure.Webhooks;

/// <summary>
/// Configuration for <see cref="WebhookDispatcher"/> enforcing an explicit HTTPS host allowlist
/// and bounded per-attempt dispatch timeout.
/// </summary>
public sealed record WebhookDispatchOptions
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromSeconds(30);

    public IReadOnlySet<string> AllowedHosts { get; }

    public IReadOnlySet<int> AllowedPorts { get; }

    public TimeSpan Timeout { get; }

    public WebhookDispatchOptions(
        IEnumerable<string> allowedHosts,
        TimeSpan? timeout = null,
        IEnumerable<int>? allowedPorts = null)
    {
        ArgumentNullException.ThrowIfNull(allowedHosts);

        var normalizedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var idn = new IdnMapping();

        foreach (string rawHost in allowedHosts)
        {
            if (string.IsNullOrWhiteSpace(rawHost))
            {
                throw new ArgumentException("Allowed host entries cannot be null or whitespace.", nameof(allowedHosts));
            }

            string trimmed = rawHost.Trim().TrimEnd('.');
            if (trimmed.Contains('/', StringComparison.Ordinal)
                || trimmed.Contains(':', StringComparison.Ordinal)
                || trimmed.Contains('@', StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Allowed host '{rawHost}' must be a bare hostname without scheme, port, path, or userinfo.",
                    nameof(allowedHosts));
            }

            string asciiHost = idn.GetAscii(trimmed).ToLowerInvariant();
            if (Uri.CheckHostName(asciiHost) == UriHostNameType.Unknown)
            {
                throw new ArgumentException($"Allowed host '{rawHost}' is not a valid hostname.", nameof(allowedHosts));
            }

            normalizedHosts.Add(asciiHost);
        }

        if (normalizedHosts.Count == 0)
        {
            throw new ArgumentException("At least one allowlisted HTTPS host must be configured.", nameof(allowedHosts));
        }

        TimeSpan effectiveTimeout = timeout ?? DefaultTimeout;
        if (effectiveTimeout <= TimeSpan.Zero || effectiveTimeout > MaxTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                $"Webhook dispatch timeout must be > 0 and <= {MaxTimeout.TotalSeconds:0} seconds.");
        }

        var normalizedPorts = new HashSet<int>();
        if (allowedPorts is null)
        {
            normalizedPorts.Add(443);
        }
        else
        {
            foreach (int port in allowedPorts)
            {
                if (port is < 1 or > 65535)
                {
                    throw new ArgumentOutOfRangeException(nameof(allowedPorts), $"Port {port} is out of range (1..65535).");
                }

                normalizedPorts.Add(port);
            }

            if (normalizedPorts.Count == 0)
            {
                throw new ArgumentException("At least one allowed port must be configured.", nameof(allowedPorts));
            }
        }

        AllowedHosts = normalizedHosts;
        AllowedPorts = normalizedPorts;
        Timeout = effectiveTimeout;
    }
}

/// <summary>
/// Resolves destination hostnames to IP addresses prior to transport dispatch so private/reserved
/// ranges and DNS-rebinding attempts can be blocked before any connection is made.
/// </summary>
public interface IWebhookDnsResolver
{
    Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken);
}

/// <summary>
/// Mockable/injected HTTP transport seam for outbound webhook delivery.
/// Implementations must connect only to <see cref="WebhookTransportRequest.PinnedAddresses"/>
/// and must never follow HTTP redirects automatically.
/// </summary>
public interface IWebhookTransport
{
    Task<WebhookTransportResponse> SendAsync(WebhookTransportRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Outbound webhook transport request with pinned public IP addresses and signed headers.
/// </summary>
public sealed record WebhookTransportRequest
{
    public required Uri DestinationUri { get; init; }

    public required IReadOnlyList<IPAddress> PinnedAddresses { get; init; }

    public required SignedWebhookPayload Payload { get; init; }

    public required IReadOnlyDictionary<string, string> Headers { get; init; }

    public required TimeSpan Timeout { get; init; }
}

/// <summary>
/// Outcome returned by <see cref="IWebhookTransport"/>.
/// </summary>
public sealed record WebhookTransportResponse
{
    public required int StatusCode { get; init; }

    public Uri? RedirectLocation { get; init; }

    public IPAddress? ConnectedAddress { get; init; }

    public string? Diagnostic { get; init; }
}

/// <summary>
/// Classification of a webhook dispatch attempt.
/// </summary>
public enum WebhookDispatchStatus
{
    Delivered = 0,
    Blocked = 1,
    TimedOut = 2,
    RemoteRejected = 3,
    TransportError = 4
}

/// <summary>
/// Specific security or policy reason a webhook dispatch was blocked before or during transport.
/// </summary>
public enum WebhookDispatchBlockReason
{
    None = 0,
    InvalidDestination = 1,
    InsecureScheme = 2,
    UserInfoNotAllowed = 3,
    HostNotAllowlisted = 4,
    PortNotAllowed = 5,
    DnsResolutionFailed = 6,
    PrivateAddressBlocked = 7,
    DnsRebindingDetected = 8,
    RedirectBlocked = 9
}

/// <summary>
/// Structured result of <see cref="WebhookDispatcher.DispatchAsync"/>.
/// </summary>
public sealed record WebhookDispatchResult
{
    public required WebhookDispatchStatus Status { get; init; }

    public WebhookDispatchBlockReason BlockReason { get; init; } = WebhookDispatchBlockReason.None;

    public int? StatusCode { get; init; }

    public IPAddress? ConnectedAddress { get; init; }

    public string? Diagnostic { get; init; }

    public bool IsDelivered => Status == WebhookDispatchStatus.Delivered;

    public static WebhookDispatchResult Delivered(int statusCode, IPAddress? connectedAddress = null) =>
        new()
        {
            Status = WebhookDispatchStatus.Delivered,
            StatusCode = statusCode,
            ConnectedAddress = connectedAddress
        };

    public static WebhookDispatchResult Blocked(WebhookDispatchBlockReason reason, string diagnostic, int? statusCode = null) =>
        new()
        {
            Status = WebhookDispatchStatus.Blocked,
            BlockReason = reason,
            StatusCode = statusCode,
            Diagnostic = diagnostic
        };

    public static WebhookDispatchResult TimedOut(string diagnostic) =>
        new()
        {
            Status = WebhookDispatchStatus.TimedOut,
            Diagnostic = diagnostic
        };

    public static WebhookDispatchResult RemoteRejected(int statusCode, string? diagnostic = null) =>
        new()
        {
            Status = WebhookDispatchStatus.RemoteRejected,
            StatusCode = statusCode,
            Diagnostic = diagnostic
        };

    public static WebhookDispatchResult TransportError(string diagnostic) =>
        new()
        {
            Status = WebhookDispatchStatus.TransportError,
            Diagnostic = diagnostic
        };
}

/// <summary>
/// Validates IP addresses against private, loopback, link-local, multicast, and reserved ranges.
/// </summary>
public static class WebhookAddressPolicy
{
    public static IPAddress Normalize(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    public static bool IsPublicRoutable(IPAddress address)
    {
        IPAddress normalized = Normalize(address);

        if (normalized.AddressFamily == AddressFamily.InterNetwork)
        {
            return IsPublicIpv4(normalized);
        }

        if (normalized.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return IsPublicIpv6(normalized);
        }

        return false;
    }

    private static bool IsPublicIpv4(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out int written) || written != 4)
        {
            return false;
        }

        byte b0 = bytes[0];
        byte b1 = bytes[1];
        byte b2 = bytes[2];

        // 0.0.0.0/8 (unspecified / this network)
        if (b0 == 0)
        {
            return false;
        }

        // 10.0.0.0/8 (RFC 1918 private)
        if (b0 == 10)
        {
            return false;
        }

        // 100.64.0.0/10 (RFC 6598 CGNAT / shared address space)
        if (b0 == 100 && b1 >= 64 && b1 <= 127)
        {
            return false;
        }

        // 127.0.0.0/8 (loopback)
        if (b0 == 127)
        {
            return false;
        }

        // 169.254.0.0/16 (link-local / cloud instance metadata)
        if (b0 == 169 && b1 == 254)
        {
            return false;
        }

        // 172.16.0.0/12 (RFC 1918 private)
        if (b0 == 172 && b1 >= 16 && b1 <= 31)
        {
            return false;
        }

        // 192.0.0.0/24 (IETF protocol assignments) & 192.0.2.0/24 (TEST-NET-1)
        if (b0 == 192 && b1 == 0 && (b2 == 0 || b2 == 2))
        {
            return false;
        }

        // 192.168.0.0/16 (RFC 1918 private)
        if (b0 == 192 && b1 == 168)
        {
            return false;
        }

        // 198.18.0.0/15 (benchmarking)
        if (b0 == 198 && (b1 == 18 || b1 == 19))
        {
            return false;
        }

        // 198.51.100.0/24 (TEST-NET-2)
        if (b0 == 198 && b1 == 51 && b2 == 100)
        {
            return false;
        }

        // 203.0.113.0/24 (TEST-NET-3)
        if (b0 == 203 && b1 == 0 && b2 == 113)
        {
            return false;
        }

        // 224.0.0.0/4 (multicast) and 240.0.0.0/4 (reserved / broadcast)
        if (b0 >= 224)
        {
            return false;
        }

        return true;
    }

    private static bool IsPublicIpv6(IPAddress address)
    {
        if (address.Equals(IPAddress.IPv6None)
            || address.Equals(IPAddress.IPv6Loopback)
            || address.IsIPv6LinkLocal
            || address.IsIPv6Multicast
            || address.IsIPv6SiteLocal)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out int written) || written != 16)
        {
            return false;
        }

        // fc00::/7 (Unique Local Address: fc00:: and fd00::)
        if ((bytes[0] & 0xFE) == 0xFC)
        {
            return false;
        }

        // fe80::/10 (Link-local)
        if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80)
        {
            return false;
        }

        // ff00::/8 (Multicast)
        if (bytes[0] == 0xFF)
        {
            return false;
        }

        // 2001:db8::/32 (Documentation)
        if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8)
        {
            return false;
        }

        // ::/96 (IPv4-compatible / unspecified prefix)
        bool first12Zero = true;
        for (int i = 0; i < 12; i++)
        {
            if (bytes[i] != 0)
            {
                first12Zero = false;
                break;
            }
        }

        if (first12Zero)
        {
            return false;
        }

        // 64:ff9b::/96 (NAT64 well-known prefix embedding IPv4)
        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B)
        {
            bool middleZero = true;
            for (int i = 4; i < 12; i++)
            {
                if (bytes[i] != 0)
                {
                    middleZero = false;
                    break;
                }
            }

            if (middleZero)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Dispatches signed <see cref="WebhookEvent"/> payloads to allowlisted HTTPS destinations
/// with private-IP, DNS-rebinding, and redirect blocking under a bounded timeout.
/// </summary>
public sealed class WebhookDispatcher
{
    private static readonly IdnMapping Idn = new();

    private readonly WebhookDispatchOptions _options;
    private readonly WebhookSigner _signer;
    private readonly IWebhookDnsResolver _dnsResolver;
    private readonly IWebhookTransport _transport;
    private readonly TimeProvider _timeProvider;

    public WebhookDispatcher(
        WebhookDispatchOptions options,
        WebhookSigner signer,
        IWebhookDnsResolver dnsResolver,
        IWebhookTransport transport,
        TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _signer = signer ?? throw new ArgumentNullException(nameof(signer));
        _dnsResolver = dnsResolver ?? throw new ArgumentNullException(nameof(dnsResolver));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<WebhookDispatchResult> DispatchAsync(
        Uri destinationUri,
        WebhookEvent webhookEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destinationUri);
        WebhookEventInvariants.Validate(webhookEvent);

        if (!destinationUri.IsAbsoluteUri)
        {
            return WebhookDispatchResult.Blocked(
                WebhookDispatchBlockReason.InvalidDestination,
                "Webhook destination URI must be absolute.");
        }

        if (!string.Equals(destinationUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return WebhookDispatchResult.Blocked(
                WebhookDispatchBlockReason.InsecureScheme,
                $"Webhook destination scheme '{destinationUri.Scheme}' is not allowed; only HTTPS is permitted.");
        }

        if (!string.IsNullOrEmpty(destinationUri.UserInfo))
        {
            return WebhookDispatchResult.Blocked(
                WebhookDispatchBlockReason.UserInfoNotAllowed,
                "Webhook destination URI must not contain userinfo credentials.");
        }

        if (!string.IsNullOrEmpty(destinationUri.Fragment))
        {
            return WebhookDispatchResult.Blocked(
                WebhookDispatchBlockReason.InvalidDestination,
                "Webhook destination URI must not contain a fragment.");
        }

        string rawHost = destinationUri.IdnHost.TrimEnd('.');
        if (string.IsNullOrWhiteSpace(rawHost))
        {
            return WebhookDispatchResult.Blocked(
                WebhookDispatchBlockReason.InvalidDestination,
                "Webhook destination URI is missing a host.");
        }

        string normalizedHost = Idn.GetAscii(rawHost).ToLowerInvariant();

        if (IPAddress.TryParse(normalizedHost, out IPAddress? literalIp)
            && !WebhookAddressPolicy.IsPublicRoutable(literalIp))
        {
            return WebhookDispatchResult.Blocked(
                WebhookDispatchBlockReason.PrivateAddressBlocked,
                $"Webhook destination IP '{literalIp}' is in a private or reserved range.");
        }

        if (!_options.AllowedHosts.Contains(normalizedHost))
        {
            return WebhookDispatchResult.Blocked(
                WebhookDispatchBlockReason.HostNotAllowlisted,
                $"Webhook destination host '{normalizedHost}' is not in the configured HTTPS allowlist.");
        }

        if (!_options.AllowedPorts.Contains(destinationUri.Port))
        {
            return WebhookDispatchResult.Blocked(
                WebhookDispatchBlockReason.PortNotAllowed,
                $"Webhook destination port {destinationUri.Port} is not allowed.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.Timeout);

        IReadOnlyList<IPAddress> resolvedAddresses;
        try
        {
            resolvedAddresses = await _dnsResolver.ResolveAsync(normalizedHost, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return WebhookDispatchResult.TimedOut(
                $"Webhook DNS resolution exceeded the {_options.Timeout.TotalMilliseconds:0} ms timeout.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return WebhookDispatchResult.Blocked(
                WebhookDispatchBlockReason.DnsResolutionFailed,
                $"Webhook DNS resolution failed for '{normalizedHost}': {ex.Message}");
        }

        if (resolvedAddresses is null || resolvedAddresses.Count == 0)
        {
            return WebhookDispatchResult.Blocked(
                WebhookDispatchBlockReason.DnsResolutionFailed,
                $"Webhook DNS resolution returned no addresses for '{normalizedHost}'.");
        }

        var pinnedAddresses = new List<IPAddress>(resolvedAddresses.Count);
        foreach (IPAddress candidate in resolvedAddresses)
        {
            if (candidate is null)
            {
                return WebhookDispatchResult.Blocked(
                    WebhookDispatchBlockReason.DnsResolutionFailed,
                    $"Webhook DNS resolution returned a null address for '{normalizedHost}'.");
            }

            if (!WebhookAddressPolicy.IsPublicRoutable(candidate))
            {
                return WebhookDispatchResult.Blocked(
                    WebhookDispatchBlockReason.PrivateAddressBlocked,
                    $"Resolved address '{candidate}' for '{normalizedHost}' is private or reserved.");
            }

            pinnedAddresses.Add(WebhookAddressPolicy.Normalize(candidate));
        }

        SignedWebhookPayload signedPayload = _signer.Sign(webhookEvent, _timeProvider.GetUtcNow());
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [WebhookSignatureHeaders.EventId] = signedPayload.EventId,
            [WebhookSignatureHeaders.Timestamp] = signedPayload.Timestamp.ToString(CultureInfo.InvariantCulture),
            [WebhookSignatureHeaders.Signature] = signedPayload.Signature
        };

        var transportRequest = new WebhookTransportRequest
        {
            DestinationUri = destinationUri,
            PinnedAddresses = pinnedAddresses.AsReadOnly(),
            Payload = signedPayload,
            Headers = headers,
            Timeout = _options.Timeout
        };

        WebhookTransportResponse response;
        try
        {
            response = await _transport.SendAsync(transportRequest, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return WebhookDispatchResult.TimedOut(
                $"Webhook dispatch exceeded the {_options.Timeout.TotalMilliseconds:0} ms timeout.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return WebhookDispatchResult.TransportError($"Webhook transport failed: {ex.Message}");
        }

        if (response.ConnectedAddress is not null)
        {
            IPAddress connected = WebhookAddressPolicy.Normalize(response.ConnectedAddress);
            if (!WebhookAddressPolicy.IsPublicRoutable(connected) || !pinnedAddresses.Contains(connected))
            {
                return WebhookDispatchResult.Blocked(
                    WebhookDispatchBlockReason.DnsRebindingDetected,
                    $"Transport connected to '{response.ConnectedAddress}' which does not match pinned public addresses.",
                    response.StatusCode);
            }
        }

        if (response.RedirectLocation is not null || response.StatusCode is >= 300 and < 400)
        {
            return WebhookDispatchResult.Blocked(
                WebhookDispatchBlockReason.RedirectBlocked,
                $"Webhook HTTP redirect ({response.StatusCode}) was blocked.",
                response.StatusCode);
        }

        if (response.StatusCode is >= 200 and < 300)
        {
            return WebhookDispatchResult.Delivered(response.StatusCode, response.ConnectedAddress);
        }

        return WebhookDispatchResult.RemoteRejected(response.StatusCode, response.Diagnostic);
    }
}
