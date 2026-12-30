using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Mailer.Api.Hosting;
using Mailer.Api.Endpoints;
using Mailer.Api.Security;
using Mailer.Application.Domains;
using Mailer.Application.Intake;
using Mailer.Application.Status;
using Mailer.Application.Templates;
using Mailer.Application.Usage;
using Mailer.Contracts;
using Mailer.Domain.Security;
using Mailer.Domain.Messages;
using Mailer.Domain.Templates;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);

// Composition gate: runs before the web host is built and before any adapter, provider or
// transport is constructed. Unsafe local configuration fails the process here, so it can
// never reach a real SES or public SMTP endpoint.
Dictionary<string, string?> settings = new(StringComparer.Ordinal)
{
    ["Mailer:Transport:RuntimeMode"] = builder.Configuration["Mailer:Transport:RuntimeMode"],
    ["Mailer:Transport:SmtpHost"] = builder.Configuration["Mailer:Transport:SmtpHost"],
    ["Mailer:Transport:SenderAddress"] = builder.Configuration["Mailer:Transport:SenderAddress"],
    ["Mailer:Transport:Recipients"] = string.Join(
        ",",
        builder.Configuration.GetSection("Mailer:Transport:Recipients").Get<string[]>() ?? ["alice@example.com"]),
    ["Mailer:Ses:Region"] = builder.Configuration["Mailer:Ses:Region"],
    ["Mailer:Ses:AccessKeyId"] = builder.Configuration["Mailer:Ses:AccessKeyId"],
    ["Mailer:Ses:SecretAccessKey"] = builder.Configuration["Mailer:Ses:SecretAccessKey"]
};

LocalHostStartupGate.Validate(settings);

// Composition root: authentication and authorization for the scoped API-key scheme, the
// application intake service over the host-supplied durable ports, and both endpoint groups
// (POST /v1/messages and GET /v1/messages/{messageId}). The fail-closed defaults below
// refuse intake and status work until their durable ports are configured.
builder.Services
    .AddAuthentication(ApiKeyAuthenticationOptions.DefaultSchemeName)
    .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
        ApiKeyAuthenticationOptions.DefaultSchemeName,
        options => options.ForwardDefaultSelector = PortalEndpoints.SelectDefaultAuthentication)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, PortalEndpoints.SkipApiKeyHandler>(
        PortalEndpoints.SkipApiKeyScheme,
        _ => { });
builder.Services.AddAuthorization();
builder.Services.AddSingleton<IApiCredentialLookup>(new ConfigurationApiCredentialLookup(builder.Configuration));
bool localIntakeEnabled = builder.Configuration.GetValue<bool>("Mailer:Intake:LocalPostgreSqlEnabled");
bool protectedSnapshotsEnabled = builder.Configuration.GetValue<bool>("Mailer:Intake:LocalProtectedSnapshotsEnabled");
if (protectedSnapshotsEnabled)
{
    if (!localIntakeEnabled)
    {
        throw new InvalidOperationException("Protected render snapshots require local PostgreSQL intake.");
    }

    builder.Services.AddScoped<RenderSnapshotService>();
    PostgresIntakeSnapshotWriter.Register(builder.Services);
}
else
{
    builder.Services.AddSingleton<RenderSnapshotService>();
}

builder.Services.AddScoped<MessageIntakeService>(serviceProvider => new MessageIntakeService(
    serviceProvider.GetRequiredService<ISenderIdentityLookup>(),
    serviceProvider.GetRequiredService<IIntakeStore>(),
    serviceProvider.GetRequiredService<IIntakeQuota>(),
    serviceProvider.GetRequiredService<ITemplateVersionReader>(),
    serviceProvider.GetRequiredService<RenderSnapshotService>(),
    IntakeLimits.Default,
    RecipientValidationMode.Local,
    serviceProvider.GetService<IIntakeTransaction>(),
    serviceProvider.GetService<IScopedSenderIdentityReader>(),
    serviceProvider.GetService<IScopedTemplateVersionReader>(),
    serviceProvider.GetService<IIntakeRenderSnapshotWriter>()));
builder.Services.AddScoped<BatchIntakeService>(serviceProvider => new BatchIntakeService(
    serviceProvider.GetRequiredService<MessageIntakeService>(),
    serviceProvider.GetRequiredService<IMessageStatusReader>(),
    BatchLimits.Default));

if (localIntakeEnabled)
{
    PostgresIntakePorts.Register(builder.Services,
        builder.Configuration.GetConnectionString("MailerIntake"),
        builder.Configuration["Mailer:Intake:LocalQuotaLimit"]);
}
else
{
    builder.Services.AddScoped<IIntakeStore, UnconfiguredIntakeStore>();
    builder.Services.AddScoped<IIntakeQuota, UnconfiguredIntakeQuota>();
    builder.Services.AddScoped<IMessageStatusReader, UnconfiguredStatusReader>();
}

// Default lookup implementations fail closed when an authorized host binding is absent.
builder.Services.AddScoped<EventQueryEndpoints.IEventQueryReader, UnconfiguredEventQueryReader>();
builder.Services.AddScoped<IUsageQueryReader, UnconfiguredUsageQueryReader>();
builder.Services.AddScoped<DomainEndpoints.IDomainChallengePort, UnconfiguredDomainChallengePort>();
builder.Services.AddSingleton<IDnsTxtResolver, UnconfiguredDnsTxtResolver>();
builder.Services.AddScoped<ITemplateVersionReader, UnconfiguredTemplateReader>();
builder.Services.AddSingleton<ISenderIdentityLookup, UnconfiguredSenderLookup>();

var suppressionsEnabled = builder.Configuration.GetValue<bool>("Mailer:Endpoints:SuppressionsEnabled");
var portalEnabled = builder.Configuration.GetValue<bool>("Mailer:Endpoints:PortalEnabled");
if ((suppressionsEnabled || portalEnabled) &&
    builder.Configuration.GetConnectionString("MailerSuppressionRead") is { } suppressionConnection &&
    !string.IsNullOrWhiteSpace(suppressionConnection))
{
    PostgresSuppressionQueryReader.Register(builder.Services, suppressionConnection);
}
if (portalEnabled &&
    builder.Configuration.GetConnectionString("MailerPortalEventRead") is { } eventReadConnection &&
    !string.IsNullOrWhiteSpace(eventReadConnection))
{
    PostgresPortalEventQueryReader.Register(builder.Services, eventReadConnection);
}
if (portalEnabled &&
    builder.Configuration.GetConnectionString("MailerPortalDomainRead") is { } domainReadConnection &&
    !string.IsNullOrWhiteSpace(domainReadConnection))
{
    PostgresPortalDomainStatusReader.Register(builder.Services, domainReadConnection);
}
if (portalEnabled &&
    builder.Configuration.GetConnectionString("MailerPortalUsageRead") is { } usageReadConnection &&
    !string.IsNullOrWhiteSpace(usageReadConnection))
{
    PostgresPortalUsageQueryReader.Register(builder.Services, usageReadConnection);
}
if (portalEnabled &&
    builder.Configuration.GetConnectionString("MailerPortalFeedbackHealthRead") is { } feedbackReadConnection &&
    !string.IsNullOrWhiteSpace(feedbackReadConnection))
{
    PostgresPortalFeedbackHealthReader.Register(builder.Services, feedbackReadConnection);
}
if (portalEnabled &&
    builder.Configuration.GetConnectionString("MailerPortalSupport") is { } supportConnection &&
    !string.IsNullOrWhiteSpace(supportConnection))
{
    PostgresPortalSupportReader.Register(builder.Services, supportConnection);
}
if (portalEnabled &&
    builder.Configuration.GetConnectionString("MailerPortalAuthorizationRead") is { } portalAuthorizationConnection &&
    !string.IsNullOrWhiteSpace(portalAuthorizationConnection))
{
    PostgresPortalGrantResolver.Register(builder.Services, portalAuthorizationConnection);
}

var app = builder.Build();
if (protectedSnapshotsEnabled)
{
    PostgresIntakeSnapshotWriter.RequireDedicatedProvider(app.Services);
}

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapMessageIntakeEndpoints();
app.MapBatchEndpoints();
app.MapMessageStatusEndpoints();
app.MapEventQueryEndpoints();
app.MapUsageEndpoints();
app.MapDomainEndpoints();
if (builder.Configuration.GetValue<bool>("Mailer:Endpoints:UnsubscribeEnabled"))
{
    app.MapUnsubscribeEndpoints();
}

if (suppressionsEnabled)
{
    app.MapSuppressionEndpoints();
}

if (portalEnabled)
{
    app.MapPortalEndpoints();
}

app.Logger.LogInformation(
    "Mailer API host started; GET /health is available. Local transport: SMTP {SmtpHost}, " +
    "{RecipientCount} synthetic recipient(s), sender {SenderAddress}.",
    builder.Configuration["Mailer:Transport:SmtpHost"] ?? "127.0.0.1",
    CountRecipients(builder.Configuration),
    builder.Configuration["Mailer:Transport:SenderAddress"] ?? "news@example.com");

app.Run();

static int CountRecipients(IConfiguration configuration)
{
    string[] recipients = configuration.GetSection("Mailer:Transport:Recipients").Get<string[]>() ?? ["alice@example.com"];
    return recipients.Length;
}

namespace Mailer.Api.Hosting
{
    /// <summary>
    /// Successful startup authorization for the local/test composition root. Only produced
    /// after every check passes, so a caller that receives one may build the web host and
    /// inject a fake or mocked transport; a caller that receives nothing has failed closed.
    /// </summary>
    public sealed record LocalHostStartupAuthorization(
        string RuntimeMode,
        string SmtpHost,
        string SenderAddress,
        IReadOnlyList<string> Recipients,
        DateTimeOffset ValidatedAtUtc);

    /// <summary>
    /// Startup validation for the API composition root. It enforces the same boundary as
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

            /// <summary>
            /// Local composition-root credential lookup. Reads server-issued credentials from the
            /// Mailer:ApiCredentials configuration section; the raw key is never logged or retained and the
            /// lookup hashes the presented key before returning a stored credential. An absent or empty
            /// section yields no credentials, which fails closed with 401. The test composition overrides
            /// this registration with its fixed fixture credentials.
            /// </summary>
            internal sealed class ConfigurationApiCredentialLookup : IApiCredentialLookup
            {
                private readonly Dictionary<string, ApiCredential> _credentials;

                public ConfigurationApiCredentialLookup(IConfiguration configuration)
                {
                    var entries = configuration.GetSection("Mailer:ApiCredentials").Get<ApiCredentialConfiguration[]>() ?? [];
                    var map = new Dictionary<string, ApiCredential>(StringComparer.Ordinal);

                    foreach (ApiCredentialConfiguration entry in entries)
                    {
                        if (string.IsNullOrWhiteSpace(entry.Key))
                        {
                            continue;
                        }

                        Guid id = Guid.TryParse(entry.Id, out Guid parsedId) ? parsedId : Guid.NewGuid();
                        Scope scope = Scope.Create(
                            TenantId.Create(entry.Tenant ?? throw new InvalidOperationException("Mailer:ApiCredentials tenant is required.")),
                            AppId.Create(entry.App ?? throw new InvalidOperationException("Mailer:ApiCredentials app is required.")),
                            StreamId.Create(entry.Stream ?? throw new InvalidOperationException("Mailer:ApiCredentials stream is required.")));

                        ApiCredential credential = ApiCredential.Create(
                            id,
                            scope,
                            entry.Key,
                            ParseTime(entry.ExpiresAt),
                            ParseTime(entry.RevokedAt));
                        map[credential.KeyHash] = credential;
                    }

                    _credentials = map;
                }

                public ApiCredential? FindByPresentedKey(string? presentedKey)
                {
                    if (string.IsNullOrEmpty(presentedKey))
                    {
                        return null;
                    }

                    string digest = ApiCredential.ComputeKeyHash(presentedKey);
                    return _credentials.TryGetValue(digest, out ApiCredential? credential) ? credential : null;
                }

                private static DateTimeOffset? ParseTime(string? value) =>
                    string.IsNullOrWhiteSpace(value)
                        ? null
                        : DateTimeOffset.Parse(
                            value,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind);

                private sealed record ApiCredentialConfiguration(
                    string? Id,
                    string? Key,
                    string? Tenant,
                    string? App,
                    string? Stream,
                    string? ExpiresAt,
                    string? RevokedAt);
    }

    /// <summary>
    /// Fail-closed default for the durable intake store when the host has not supplied the
    /// persistence composition. It never acknowledges: the endpoint maps the exception to a typed
    /// 503 and commits nothing. The host/test composition replaces it with the authorized store.
    /// </summary>
    internal sealed class UnconfiguredIntakeStore : IIntakeStore
    {
        public Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "The durable intake store is not configured; refusing to acknowledge intake.");
    }

    /// <summary>Fail-closed default for the durable quota reservation port.</summary>
    internal sealed class UnconfiguredIntakeQuota : IIntakeQuota
    {
        public Task<QuotaReservationResult> ReserveAsync(
            Scope scope,
            string reservationKey,
            int units,
            DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "The durable quota store is not configured; refusing to reserve quota.");
    }

    /// <summary>Fail-closed default for the scoped status reader: unknown, never fabricated.</summary>
    internal sealed class UnconfiguredStatusReader : IMessageStatusReader
    {
        public Task<MessageStatus?> ReadAsync(
            MessageStatusQuery query,
            CancellationToken cancellationToken = default) => Task.FromResult<MessageStatus?>(null);
    }

    /// <summary>Fail-closed default for the scoped event query reader: refuses when unconfigured.</summary>
    internal sealed class UnconfiguredEventQueryReader : EventQueryEndpoints.IEventQueryReader
    {
        public Task<EventQueryEndpoints.EventQueryResponse> ReadAsync(
            EventQueryEndpoints.EventQueryRequest query,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "The event query reader is not configured; refusing to serve events.");
    }

    /// <summary>Fail-closed default for the scoped usage query reader: refuses when unconfigured.</summary>
    internal sealed class UnconfiguredUsageQueryReader : IUsageQueryReader
    {
        public Task<UsageQueryResult> ReadAsync(
            UsageQuery query,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "The usage query reader is not configured; refusing to serve usage.");
    }

    /// <summary>Fail-closed default for the scoped domain challenge store: refuses when unconfigured.</summary>
    internal sealed class UnconfiguredDomainChallengePort : DomainEndpoints.IDomainChallengePort
    {
        public Task<DomainChallenge> CreateChallengeAsync(
            DomainChallenge challenge,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "The domain challenge store is not configured; refusing to issue challenges.");

        public Task<DomainChallenge?> GetChallengeAsync(
            Scope scope,
            Guid challengeId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "The domain challenge store is not configured; refusing to read challenges.");

        public Task<DomainChallenge?> FindByTokenAsync(
            string verificationToken,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "The domain challenge store is not configured; refusing to query token ownership.");

        public Task<DomainChallenge> SaveVerificationAsync(
            DomainChallenge challenge,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "The domain challenge store is not configured; refusing to save verification state.");
    }

    /// <summary>Fail-closed default for private DNS TXT resolution: refuses when unconfigured.</summary>
    internal sealed class UnconfiguredDnsTxtResolver : IDnsTxtResolver
    {
        public Task<IReadOnlyList<string>> ResolveTxtRecordsAsync(
            string recordName,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "The private DNS TXT resolver is not configured; refusing to verify domains.");
    }

    /// <summary>Fail-closed default for template resolution: no unpublished/fabricated version.</summary>
    internal sealed class UnconfiguredTemplateReader : ITemplateVersionReader
    {
        public Task<TemplateVersion?> GetPublishedVersionAsync(
            string templateId,
            int templateVersion,
            CancellationToken cancellationToken = default) => Task.FromResult<TemplateVersion?>(null);

        public Task<TemplateVariableSchema?> GetSchemaAsync(
            string templateId,
            int templateVersion,
            CancellationToken cancellationToken = default) => Task.FromResult<TemplateVariableSchema?>(null);
    }

    /// <summary>Fail-closed default for sender authorization: no identity is assumed.</summary>
    internal sealed class UnconfiguredSenderLookup : ISenderIdentityLookup
    {
        public bool TryGet(string? senderIdentityId, out SenderIdentity identity)
        {
            identity = default;
            return false;
        }
    }
}
