using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace Mailer.Infrastructure;

/// <summary>
/// One local/test submission context as the composition root observes it before any adapter
/// is constructed. It carries no transport object, no delegate and no credential value: the
/// guard can only decide, so it can never be used to smuggle a real client past a denial.
/// </summary>
public sealed record LocalTransportRequest
{
    /// <summary>Upper bound for recipients per submission; larger lists are refused, not truncated.</summary>
    public const int MaxRecipients = 50;

    /// <summary>Upper bound for one address, including the local part and domain.</summary>
    public const int MaxAddressLength = 254;

    public required RuntimeMode Mode { get; init; }

    public required IReadOnlyList<string> Recipients { get; init; }

    public required string SenderAddress { get; init; }

    public required string SmtpHost { get; init; }

    /// <summary>
    /// SES region when SES configuration exists at all. A real SES client always has a region
    /// (or credentials), so any non-blank value in local/test mode means a real client is
    /// being configured. The guard never resolves, reads or validates credentials.
    /// </summary>
    public string? SesRegion { get; init; }

    /// <summary>True when SES credentials are present; credentials alone also mean a real client.</summary>
    public bool SesCredentialsPresent { get; init; }
}

/// <summary>
/// Successful local-mode authorization. It is only produced after every check passes, so a
/// caller that receives one can proceed to build the fake/injected transport; a caller that
/// receives nothing has failed closed.
/// </summary>
public sealed record LocalTransportAuthorization
{
    public required RuntimeMode Mode { get; init; }

    public required int RecipientCount { get; init; }

    public required string SenderAddress { get; init; }

    public required string SmtpHost { get; init; }

    public required DateTimeOffset ValidatedAtUtc { get; init; }
}

/// <summary>
/// Raised when a local/test request is not safe. Carries every observed reason so a startup
/// or pre-send failure reports the whole configuration problem instead of one symptom at a time.
/// </summary>
public sealed class LocalTransportGuardException : InvalidOperationException
{
    public LocalTransportGuardException(IReadOnlyList<string> reasons)
        : base("Local transport validation failed: " + string.Join("; ", reasons))
    {
        Reasons = reasons;
    }

    public IReadOnlyList<string> Reasons { get; }
}

/// <summary>
/// Enforces the local/test boundary before any adapter is constructed: a real SES client, a
/// real (public or non-private) SMTP host, and non-synthetic recipients or sender are all
/// rejected, and the failure is fail-closed (no authorization, no send path).
///
/// The guard is pure: it performs no I/O, no DNS lookup, no credential resolution and no
/// transport call. Composition roots (API, worker) must call it before constructing an
/// adapter; wiring of the call sites is owned by the host composition story, not here.
/// </summary>
public static class LocalTransportGuard
{
    private static readonly string[] SyntheticDomains =
    [
        "example.com",
        "example.net",
        "example.org",
        "example.edu"
    ];

    /// <summary>
    /// Validates a request and returns the authorization, or throws
    /// <see cref="LocalTransportGuardException"/> when any check fails.
    /// </summary>
    public static LocalTransportAuthorization ValidateLocal(LocalTransportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        IReadOnlyList<string> reasons = CollectLocalViolations(request);
        if (reasons.Count > 0)
        {
            throw new LocalTransportGuardException(reasons);
        }

        return new LocalTransportAuthorization
        {
            Mode = request.Mode,
            RecipientCount = request.Recipients.Count,
            SenderAddress = request.SenderAddress.Trim(),
            SmtpHost = request.SmtpHost.Trim(),
            ValidatedAtUtc = DateTimeOffset.UtcNow
        };
    }

    /// <summary>
    /// Returns every violation found, or an empty list when the request is safe for local/test.
    /// Never returns an empty list for a request that should be denied; a null request throws
    /// rather than being treated as safe.
    /// </summary>
    public static IReadOnlyList<string> CollectLocalViolations(LocalTransportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var reasons = new List<string>();

        if (request.Mode != RuntimeMode.Local)
        {
            reasons.Add(
                $"Mode '{request.Mode}' is not a local/test runtime; refusing to authorize a local transport.");
        }

        if (request.SesCredentialsPresent)
        {
            reasons.Add("SES credentials are present, which configures a real SES client; local/test mode requires SES to be absent.");
        }

        if (!string.IsNullOrWhiteSpace(request.SesRegion))
        {
            reasons.Add($"SES region '{Bounded(request.SesRegion)}' configures a real SES endpoint; local/test mode requires SES to be absent.");
        }

        reasons.AddRange(CheckSmtpHost(request.SmtpHost));
        reasons.AddRange(CheckAddress(request.SenderAddress, "SenderAddress"));
        reasons.AddRange(CheckRecipients(request.Recipients));

        return reasons;
    }

    private static IReadOnlyList<string> CheckSmtpHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return ["SmtpHost is required."];
        }

        string value = host.Trim();

        if (value.Any(char.IsWhiteSpace) || value.Contains('/') || value.Contains('\\'))
        {
            return [$"SmtpHost '{Bounded(value)}' must be a plain hostname or IP address, not a URL or path."];
        }

        if (IsLocalEndpoint(value))
        {
            return [];
        }

        return [$"SmtpHost '{Bounded(value)}' is a public or nonlocal endpoint; local/test mode requires loopback or RFC1918/ULA SMTP only."];
    }

    private static IReadOnlyList<string> CheckRecipients(IReadOnlyList<string>? recipients)
    {
        if (recipients is null)
        {
            return ["Recipients must not be null."];
        }

        if (recipients.Count == 0)
        {
            return ["At least one synthetic recipient is required."];
        }

        if (recipients.Count > LocalTransportRequest.MaxRecipients)
        {
            return [$"Recipients exceeds the {LocalTransportRequest.MaxRecipients}-recipient bound (found {recipients.Count})."];
        }

        var reasons = new List<string>();
        foreach (string recipient in recipients)
        {
            reasons.AddRange(CheckAddress(recipient, "Recipient"));
        }

        return reasons;
    }

    private static IReadOnlyList<string> CheckAddress(string? value, string label)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [$"{label} is required."];
        }

        string address = value.Trim();

        if (address.Length == 0 || address.Length > LocalTransportRequest.MaxAddressLength)
        {
            return [$"{label} must be between 1 and {LocalTransportRequest.MaxAddressLength} characters."];
        }

        if (address.Any(c => c is ',' or ';' or '<' or '>' or '"' or '\\'))
        {
            return [$"{label} must be a single bare address, not a list or display name: '{Bounded(address)}'."];
        }

        if (address.Any(char.IsControl) || address.Any(char.IsWhiteSpace))
        {
            return [$"{label} must not contain whitespace or control characters (header injection): '{Bounded(address)}'."];
        }

        int at = address.IndexOf('@');
        if (at <= 0 || at != address.LastIndexOf('@'))
        {
            return [$"{label} must contain exactly one '@': '{Bounded(address)}'."];
        }

        string localPart = address[..at];
        string domain = address[(at + 1)..];

        if (localPart.Length > 64 || localPart.StartsWith('.') || localPart.EndsWith('.') || localPart.Contains(".."))
        {
            return [$"{label} has an invalid local part: '{Bounded(address)}'."];
        }

        if (domain.Length == 0 || domain.Any(char.IsControl) || domain.Any(char.IsWhiteSpace))
        {
            return [$"{label} has an invalid domain: '{Bounded(address)}'."];
        }

        if (!IsSyntheticDomain(domain))
        {
            return [$"{label} '{Bounded(address)}' is not a synthetic fixture address; use example.com/net/org/.test/.invalid/.localhost."];
        }

        return [];
    }

    private static bool IsSyntheticDomain(string domain)
    {
        string normalized = domain.TrimEnd('.').ToLowerInvariant();

        foreach (string allowed in SyntheticDomains)
        {
            if (string.Equals(normalized, allowed, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return normalized.EndsWith(".invalid", StringComparison.Ordinal)
            || normalized.EndsWith(".localhost", StringComparison.Ordinal)
            || normalized.EndsWith(".example", StringComparison.Ordinal)
            // A two-label .test name is synthetic; a longer name such as
            // example.com.evil.test is not, because the reserved suffix alone must not
            // launder an unregistered parent domain.
            || (normalized.EndsWith(".test", StringComparison.Ordinal)
                && normalized.Split('.').Length == 2);
    }

    private static bool IsLocalEndpoint(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string value = host;

        if (value.StartsWith('[') && value.EndsWith(']'))
        {
            value = value[1..^1];
        }

        if (!IPAddress.TryParse(value, out IPAddress? address))
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return IsPrivateIPv4(address.MapToIPv4());
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Loopback) || address.IsIPv6LinkLocal)
            {
                return true;
            }

            byte[] bytes = address.GetAddressBytes();

            // fc00::/7 unique-local (first byte 0xfc-0xfd) and the deprecated fec0::/10 site-local range.
            if (bytes[0] >= 0xfc && bytes[0] <= 0xfd)
            {
                return true;
            }

            if (bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0xc0)
            {
                return true;
            }

            return false;
        }

        return IsPrivateIPv4(address);
    }

    private static bool IsPrivateIPv4(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();

        if (bytes[0] == 127)
        {
            return true; // 127.0.0.0/8
        }

        if (bytes[0] == 10)
        {
            return true; // 10.0.0.0/8
        }

        if (bytes[0] == 192 && bytes[1] == 168)
        {
            return true; // 192.168.0.0/16
        }

        return bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31; // 172.16.0.0/12
    }

    private static string Bounded(string value) =>
        value.Length <= 120 ? value : string.Concat(value.AsSpan(0, 120), "...");
}