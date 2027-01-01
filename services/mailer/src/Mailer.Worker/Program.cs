using System.Collections;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Mailer.Worker.Hosting;

Dictionary<string, string?> settings = LoadConfiguration();

// Composition gate: runs before any adapter, provider or transport is constructed. Unsafe
// local configuration fails the process here, so it can never reach a real SES or public
// SMTP endpoint.
try
{
    LocalHostStartupGate.Validate(settings);
}
catch (InvalidOperationException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}

Console.WriteLine("Mailer.Worker host starting.");

// Composition-root wiring: resolve the guarded adapter request before anything else. The local
// shell has no queue and no adapter binding, so it logs the resolved family and halts; a
// nonlocal request cannot pass the guard without a verified route and scoped identity.
try
{
    AdapterFactoryRequest plan = TransportRegistration.Resolve(settings, route: null);
    Console.WriteLine(
        $"Transport registration: {plan.Kind} ({plan.TransportInstanceId}); " +
        "adapter binding is supplied by the approved composition root; no dispatch in this shell.");
}
catch (InvalidOperationException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}

// Dispatch handoff composition (MLR-0096): claim lease -> immutable snapshot -> single
// admission -> exactly one transport submission -> typed outcome, where Accepted and Unknown are
// terminal and no path requeues or retries an ambiguous handoff. The three ports and the transport
// are bound by the approved composition root, not by this shell.
Console.WriteLine(
    "Dispatch handoff ready: claim lease -> immutable snapshot -> single admission -> one transport submission -> typed outcome (Accepted/Unknown terminal; no auto retry).");

// No lease, snapshot, outcome or transport implementation is bound in this shell unless
// Mailer:LocalFixture:Enabled is explicitly true.
try
{
    if (!LocalOutboundWorkerHost.IsEnabled(settings))
    {
        Console.WriteLine(
            "No lease, snapshot, outcome or transport implementation is bound; halting safely after local validation before any dispatch.");
        return 0;
    }

    using var shutdown = new CancellationTokenSource();
    ConsoleCancelEventHandler onCancel = (_, args) =>
    {
        args.Cancel = true;
        shutdown.Cancel();
    };
    EventHandler onProcessExit = (_, _) => shutdown.Cancel();
    Console.CancelKeyPress += onCancel;
    AppDomain.CurrentDomain.ProcessExit += onProcessExit;
    try
    {
        await LocalOutboundWorkerHost.RunAsync(settings, cancellationToken: shutdown.Token).ConfigureAwait(false);
        return 0;
    }
    finally
    {
        Console.CancelKeyPress -= onCancel;
        AppDomain.CurrentDomain.ProcessExit -= onProcessExit;
    }
}
catch (OperationCanceledException)
{
    Console.WriteLine("Local fixture worker stopped cleanly.");
    return 0;
}
catch (InvalidOperationException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}

static Dictionary<string, string?> LoadConfiguration()
{
    var values = new Dictionary<string, string?>(StringComparer.Ordinal);

    foreach (string path in new[] { "appsettings.json", "appsettings.Development.json" })
    {
        if (!File.Exists(path))
        {
            continue;
        }

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        Flatten(document.RootElement, string.Empty, values);
    }

    foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
    {
        if (entry.Key is string key && key.StartsWith("Mailer__", StringComparison.Ordinal))
        {
            values[key.Replace("__", ":", StringComparison.Ordinal)] =
                Convert.ToString(entry.Value, CultureInfo.InvariantCulture);
        }
    }

    return values;
}

static void Flatten(JsonElement element, string prefix, Dictionary<string, string?> target)
{
    switch (element.ValueKind)
    {
        case JsonValueKind.Object:
            foreach (JsonProperty property in element.EnumerateObject())
            {
                Flatten(
                    property.Value,
                    prefix.Length == 0 ? property.Name : prefix + ":" + property.Name,
                    target);
            }

            break;

        case JsonValueKind.Array:
            target[prefix] =
                string.Join(",", element.EnumerateArray().Select(item => item.GetString() ?? string.Empty));
            break;

        case JsonValueKind.String:
            target[prefix] = element.GetString();
            break;

        case JsonValueKind.Number:
        case JsonValueKind.True:
        case JsonValueKind.False:
            target[prefix] = element.ToString();
            break;
    }
}

namespace Mailer.Worker.Hosting
{
    /// <summary>
    /// Successful startup authorization for the local/test composition root. Only produced
    /// after every check passes, so a caller that receives one may proceed with an injected
    /// fake or mocked transport; a caller that receives nothing has failed closed.
    /// </summary>
    public sealed record LocalHostStartupAuthorization(
        string RuntimeMode,
        string SmtpHost,
        string SenderAddress,
        IReadOnlyList<string> Recipients,
        DateTimeOffset ValidatedAtUtc);

    /// <summary>
    /// Startup validation for the worker composition root. It enforces the same boundary as
    /// Mailer.Infrastructure.LocalTransportGuard: local/test runtime only, no SES region or
    /// credentials, loopback/RFC1918/ULA SMTP only, and synthetic fixture addresses only.
    /// It is pure: no I/O, no DNS, no credential resolution and no transport call.
    /// </summary>
    public static class LocalHostStartupGate
    {
        private const int MaxRecipients = 50;

        private const int MaxAddressLength = 254;

        private static readonly string[] SyntheticDomains =
        [
            "example.com",
            "example.net",
            "example.org",
            "example.edu"
        ];

        public static LocalHostStartupAuthorization Validate(IReadOnlyDictionary<string, string?> settings)
        {
            ArgumentNullException.ThrowIfNull(settings);

            string mode = settings.GetValueOrDefault("Mailer:Transport:RuntimeMode") ?? "Local";
            string smtpHost = settings.GetValueOrDefault("Mailer:Transport:SmtpHost") ?? "127.0.0.1";
            string sender = settings.GetValueOrDefault("Mailer:Transport:SenderAddress") ?? "news@example.com";
            string recipients = settings.GetValueOrDefault("Mailer:Transport:Recipients") ?? "alice@example.com";
            string? sesRegion = settings.GetValueOrDefault("Mailer:Ses:Region");
            bool sesCredentials =
                !string.IsNullOrWhiteSpace(settings.GetValueOrDefault("Mailer:Ses:AccessKeyId")) ||
                !string.IsNullOrWhiteSpace(settings.GetValueOrDefault("Mailer:Ses:SecretAccessKey"));

            string[] recipientList = recipients
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var reasons = new List<string>();

            if (!string.Equals(mode, "Local", StringComparison.OrdinalIgnoreCase))
            {
                reasons.Add(
                    $"RuntimeMode '{mode}' is not a local/test runtime; refusing to start with a local transport.");
            }

            if (!string.IsNullOrWhiteSpace(sesRegion))
            {
                reasons.Add(
                    $"SES region '{Bounded(sesRegion)}' configures a real SES endpoint; " +
                    "local/test mode requires SES to be absent.");
            }

            if (sesCredentials)
            {
                reasons.Add(
                    "SES credentials are configured, which configures a real SES client; " +
                    "local/test mode requires SES to be absent.");
            }

            reasons.AddRange(CheckSmtpHost(smtpHost));

            if (recipientList.Length == 0)
            {
                reasons.Add("At least one synthetic recipient is required.");
            }
            else if (recipientList.Length > MaxRecipients)
            {
                reasons.Add(
                    $"Recipients exceeds the {MaxRecipients}-recipient bound (found {recipientList.Length}).");
            }

            reasons.AddRange(CheckAddress(sender, "SenderAddress"));
            foreach (string recipient in recipientList)
            {
                reasons.AddRange(CheckAddress(recipient, "Recipient"));
            }

            if (reasons.Count > 0)
            {
                throw new InvalidOperationException(
                    "Mailer local transport validation failed: " + string.Join("; ", reasons));
            }

            return new LocalHostStartupAuthorization(
                mode,
                smtpHost.Trim(),
                sender.Trim(),
                recipientList,
                DateTimeOffset.UtcNow);
        }

        private static IReadOnlyList<string> CheckSmtpHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                return ["SmtpHost is required."];
            }

            string value = host.Trim();

            if (value.Any(char.IsWhiteSpace) || value.Contains('/') || value.Contains('\\'))
            {
                return [
                    $"SmtpHost '{Bounded(value)}' must be a plain hostname or IP address, not a URL or path."
                ];
            }

            return IsLocalEndpoint(value)
                ? []
                : [
                    $"SmtpHost '{Bounded(value)}' is a public or nonlocal endpoint; " +
                    "local/test mode requires loopback or RFC1918/ULA SMTP only."
                ];
        }

        private static IReadOnlyList<string> CheckAddress(string? value, string label)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return [$"{label} is required."];
            }

            string address = value.Trim();

            if (address.Length == 0 || address.Length > MaxAddressLength)
            {
                return [$"{label} must be between 1 and {MaxAddressLength} characters."];
            }

            if (address.Any(c => c is ',' or ';' or '<' or '>' or '"' or '\\'))
            {
                return [
                    $"{label} must be a single bare address, not a list or display name: '{Bounded(address)}'."
                ];
            }

            if (address.Any(char.IsControl) || address.Any(char.IsWhiteSpace))
            {
                return [
                    $"{label} must not contain whitespace or control characters (header injection): " +
                    $"'{Bounded(address)}'."
                ];
            }

            int at = address.IndexOf('@');
            if (at <= 0 || at != address.LastIndexOf('@'))
            {
                return [$"{label} must contain exactly one '@': '{Bounded(address)}'."];
            }

            string localPart = address[..at];
            string domain = address[(at + 1)..];

            if (localPart.Length > 64 || localPart.StartsWith('.') || localPart.EndsWith('.') ||
                localPart.Contains(".."))
            {
                return [$"{label} has an invalid local part: '{Bounded(address)}'."];
            }

            if (domain.Length == 0 || domain.Any(char.IsControl) || domain.Any(char.IsWhiteSpace))
            {
                return [$"{label} has an invalid domain: '{Bounded(address)}'."];
            }

            if (!IsSyntheticDomain(domain))
            {
                return [
                    $"{label} '{Bounded(address)}' is not a synthetic fixture address; " +
                    "use example.com/net/org/.test/.invalid/.localhost."
                ];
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
                || (normalized.EndsWith(".test", StringComparison.Ordinal) &&
                    normalized.Split('.').Length == 2);
        }

        private static bool IsLocalEndpoint(string host)
        {
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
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

                // fc00::/7 unique-local and the deprecated fec0::/10 site-local range.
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
}