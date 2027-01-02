using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Routing;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Infrastructure;
using Mailer.Ports;
using Mailer.Transport.Fake;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Postgres = Mailer.Persistence.PostgreSql;

namespace Mailer.Worker.Hosting;

/// <summary>
/// Validated, immutable configuration for the default-off local fixture outbound worker host.
/// </summary>
public sealed record LocalFixtureWorkerOptions(
    string ConnectionString,
    string DatabaseName,
    string KeyRingDirectory,
    string ApplicationName,
    Scope Scope,
    Guid SenderId,
    RouteVersionId RouteVersionId,
    string RouteOptionsRef,
    PinnedTransactionalHeaders Headers,
    string HandoffNamespace,
    string CallbackNamespace,
    string LeaseOwner,
    TimeSpan PollInterval,
    TimeSpan LeaseDuration,
    TimeSpan RetryExpiry,
    bool RunOnce);

/// <summary>
/// Summary of a single bounded local fixture worker pass without handles, receipts, or PII.
/// </summary>
public sealed record LocalFixturePassSummary(
    bool RelayPublished,
    bool RelayCompleted,
    OutboundLeaseConsumerStatus ConsumerStatus,
    SubmissionOutcome? AcknowledgedOutcome,
    bool BrokerAcknowledged);

/// <summary>
/// Default-off local fixture host that composes <see cref="ScopedOutboxRelay"/>,
/// <see cref="ScopedOutboundLeaseConsumer"/>, <see cref="LocalDispatchQueue"/>, and
/// <see cref="FakeEmailTransport"/> against an explicit loopback disposable PostgreSQL fixture.
/// </summary>
public sealed class LocalOutboundWorkerHost
{
    public const string KeyEnabled = "Mailer:LocalFixture:Enabled";
    public const string KeyRunOnce = "Mailer:LocalFixture:RunOnce";
    public const string KeyConnectionString = "Mailer:LocalFixture:ConnectionString";
    public const string KeyKeyRingDirectory = "Mailer:LocalFixture:KeyRingDirectory";
    public const string KeyApplicationName = "Mailer:LocalFixture:ApplicationName";
    public const string KeyTenantId = "Mailer:LocalFixture:TenantId";
    public const string KeyAppId = "Mailer:LocalFixture:AppId";
    public const string KeyStreamId = "Mailer:LocalFixture:StreamId";
    public const string KeySenderId = "Mailer:LocalFixture:SenderId";
    public const string KeyRouteVersionId = "Mailer:LocalFixture:RouteVersionId";
    public const string KeyRouteOptionsRef = "Mailer:LocalFixture:RouteOptionsRef";
    public const string KeyFrom = "Mailer:LocalFixture:From";
    public const string KeyEnvelopeFrom = "Mailer:LocalFixture:EnvelopeFrom";
    public const string KeyReplyTo = "Mailer:LocalFixture:ReplyTo";
    public const string KeySubject = "Mailer:LocalFixture:Subject";
    public const string KeyMessageIdDomain = "Mailer:LocalFixture:MessageIdDomain";
    public const string KeyTemplateId = "Mailer:LocalFixture:TemplateId";
    public const string KeyTemplateVersion = "Mailer:LocalFixture:TemplateVersion";
    public const string KeyTemplateContentHash = "Mailer:LocalFixture:TemplateContentHash";
    public const string KeyHandoffNamespace = "Mailer:LocalFixture:HandoffNamespace";
    public const string KeyCallbackNamespace = "Mailer:LocalFixture:CallbackNamespace";
    public const string KeyLeaseOwner = "Mailer:LocalFixture:LeaseOwner";
    public const string KeyPollIntervalMs = "Mailer:LocalFixture:PollIntervalMs";
    public const string KeyLeaseDurationSeconds = "Mailer:LocalFixture:LeaseDurationSeconds";
    public const string KeyRetryExpirySeconds = "Mailer:LocalFixture:RetryExpirySeconds";

    public const string RequiredTransportKey = "fake";
    public const int MinPollIntervalMs = 50;
    public const int MaxPollIntervalMs = 60_000;
    public const int MinLeaseSeconds = 5;
    public const int MaxLeaseSeconds = 300;
    public const int MinRetryExpirySeconds = 10;
    public const int MaxRetryExpirySeconds = 3_600;

    private static readonly string[] DisposableDbPrefixes =
    [
        "mailer_intake_",
        "mailer_fixture_",
        "mailer_test_"
    ];

    private static readonly string[] ForbiddenDbFragments =
    [
        "prod",
        "staging",
        "shared",
        "live"
    ];

    private static readonly string[] ForbiddenDbNames =
    [
        "postgres",
        "mailer",
        "template0",
        "template1"
    ];

    private static readonly string[] SyntheticDomains =
    [
        "example.com",
        "example.net",
        "example.org",
        "example.edu"
    ];

    /// <summary>
    /// Returns whether local fixture mode is explicitly enabled. Any non-boolean value fails closed.
    /// </summary>
    public static bool IsEnabled(IReadOnlyDictionary<string, string?> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return ParseOptionalBool(settings.GetValueOrDefault(KeyEnabled), KeyEnabled, defaultValue: false);
    }

    /// <summary>
    /// Validates all local fixture configuration before any database, key ring, broker, or transport is constructed.
    /// </summary>
    public static LocalFixtureWorkerOptions ValidateConfiguration(IReadOnlyDictionary<string, string?> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!IsEnabled(settings))
        {
            throw new InvalidOperationException("Local fixture worker mode is disabled.");
        }

        LocalHostStartupGate.Validate(settings);
        RejectNonFakeOrRemoteSettings(settings);

        AdapterFactoryRequest plan = TransportRegistration.Resolve(settings, route: null);
        if (plan.Kind != TransportAdapterKind.Fake
            || !string.Equals(plan.TransportInstanceId, FakeEmailTransport.DefaultTransportInstanceId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Local fixture worker requires fake transport '{FakeEmailTransport.DefaultTransportInstanceId}', "
                + $"but resolved '{plan.Kind}' ({plan.TransportInstanceId}).");
        }

        string connectionString = RequireNonEmpty(settings, KeyConnectionString);
        string databaseName = ValidateDisposableLoopbackPostgres(connectionString);

        string keyRingDirectory = RequireNonEmpty(settings, KeyKeyRingDirectory);
        string applicationName = RequireNonEmpty(settings, KeyApplicationName);
        ValidateExistingKeyRing(keyRingDirectory);

        Scope scope = ParseScope(settings);
        Guid senderId = ParseGuid(settings, KeySenderId);
        RouteVersionId routeVersionId = ParseRouteVersionId(settings, KeyRouteVersionId);
        string routeOptionsRef = RequireNonEmpty(settings, KeyRouteOptionsRef);

        string from = ValidateSyntheticAddress(settings.GetValueOrDefault(KeyFrom), KeyFrom);
        string envelopeFrom = ValidateSyntheticAddress(settings.GetValueOrDefault(KeyEnvelopeFrom), KeyEnvelopeFrom);
        string? rawReplyTo = settings.GetValueOrDefault(KeyReplyTo);
        string? replyTo = string.IsNullOrWhiteSpace(rawReplyTo)
            ? null
            : ValidateSyntheticAddress(rawReplyTo, KeyReplyTo);

        string subject = RequireNonEmpty(settings, KeySubject);
        string messageIdDomain = ValidateSyntheticDnsDomain(settings.GetValueOrDefault(KeyMessageIdDomain), KeyMessageIdDomain);
        string templateId = RequireNonEmpty(settings, KeyTemplateId);
        int templateVersion = ParseBoundedInt(settings, KeyTemplateVersion, 1, int.MaxValue, required: true, defaultValue: 0);
        string templateContentHash = RequireNonEmpty(settings, KeyTemplateContentHash);
        string handoffNamespace = RequireNonEmpty(settings, KeyHandoffNamespace);
        string callbackNamespace = RequireNonEmpty(settings, KeyCallbackNamespace);

        string leaseOwner = (settings.GetValueOrDefault(KeyLeaseOwner) ?? "local-fixture-worker").Trim();
        if (leaseOwner.Length == 0 || leaseOwner.Any(char.IsWhiteSpace))
        {
            throw new InvalidOperationException($"{KeyLeaseOwner} must be a non-empty identifier without whitespace.");
        }

        int pollIntervalMs = ParseBoundedInt(settings, KeyPollIntervalMs, MinPollIntervalMs, MaxPollIntervalMs, required: false, defaultValue: 250);
        int leaseSeconds = ParseBoundedInt(settings, KeyLeaseDurationSeconds, MinLeaseSeconds, MaxLeaseSeconds, required: false, defaultValue: 30);
        int retryExpirySeconds = ParseBoundedInt(settings, KeyRetryExpirySeconds, MinRetryExpirySeconds, MaxRetryExpirySeconds, required: false, defaultValue: 300);
        if (retryExpirySeconds < leaseSeconds)
        {
            throw new InvalidOperationException($"{KeyRetryExpirySeconds} ({retryExpirySeconds}) must be >= {KeyLeaseDurationSeconds} ({leaseSeconds}).");
        }

        bool runOnce = ParseOptionalBool(settings.GetValueOrDefault(KeyRunOnce), KeyRunOnce, defaultValue: false);

        var headers = new PinnedTransactionalHeaders
        {
            Scope = scope,
            SenderId = senderId,
            RouteVersion = routeVersionId,
            RouteOptionsRef = routeOptionsRef,
            TemplateId = templateId,
            TemplateVersion = templateVersion,
            TemplateContentHash = templateContentHash,
            MailClass = UnsubscribeMailClass.Transactional,
            From = from,
            EnvelopeFrom = envelopeFrom,
            ReplyTo = replyTo,
            Subject = subject,
            MessageIdDomain = messageIdDomain
        };

        return new LocalFixtureWorkerOptions(
            connectionString,
            databaseName,
            keyRingDirectory,
            applicationName,
            scope,
            senderId,
            routeVersionId,
            routeOptionsRef,
            headers,
            handoffNamespace,
            callbackNamespace,
            leaseOwner,
            TimeSpan.FromMilliseconds(pollIntervalMs),
            TimeSpan.FromSeconds(leaseSeconds),
            TimeSpan.FromSeconds(retryExpirySeconds),
            runOnce);
    }

    /// <summary>
    /// Validates configuration, verifies the persisted fake route before constructing any transport,
    /// and runs the bounded local fixture worker loop.
    /// </summary>
    public static async Task<IReadOnlyList<LocalFixturePassSummary>> RunAsync(
        IReadOnlyDictionary<string, string?> settings,
        TimeProvider? clock = null,
        TextWriter? output = null,
        CancellationToken cancellationToken = default)
    {
        LocalFixtureWorkerOptions options = ValidateConfiguration(settings);
        TimeProvider effectiveClock = clock ?? TimeProvider.System;
        TextWriter writer = output ?? Console.Out;

        var contexts = new PostgresContextFactory(options.ConnectionString);
        RouteVersion route = await LoadAndValidateFakeRouteAsync(contexts, options, cancellationToken)
            .ConfigureAwait(false);

        IDataProtectionProvider dataProtection = DataProtectionProvider.Create(
            new DirectoryInfo(options.KeyRingDirectory),
            builder => builder.SetApplicationName(options.ApplicationName));

        var transport = new FakeEmailTransport(
            FakeEmailTransport.DefaultTransportInstanceId,
            allowNonFixtureAddresses: false,
            () => effectiveClock.GetUtcNow());

        var queue = new LocalDispatchQueue(() => effectiveClock.GetUtcNow());
        var pauses = new RoutePauseService(effectiveClock);
        var health = new RouteHealthService(effectiveClock);

        var relay = new ScopedOutboxRelay(
            contexts,
            queue,
            options.Scope,
            route.Id,
            options.LeaseOwner,
            options.LeaseDuration,
            effectiveClock);

        var consumer = new ScopedOutboundLeaseConsumer(
            contexts,
            dataProtection,
            queue,
            options.Scope,
            route,
            transport,
            pauses,
            health,
            options.HandoffNamespace,
            options.CallbackNamespace,
            options.LeaseOwner,
            options.LeaseDuration,
            effectiveClock);

        await writer.WriteLineAsync(
            $"Local fixture worker active for scope {options.Scope} on disposable database '{options.DatabaseName}' using {FakeEmailTransport.DefaultTransportInstanceId}.")
            .ConfigureAwait(false);

        var passes = new List<LocalFixturePassSummary>();
        while (!cancellationToken.IsCancellationRequested)
        {
            DateTimeOffset now = effectiveClock.GetUtcNow();
            OutboxRelayResult relayResult = await relay.RunOnceAsync(now, cancellationToken).ConfigureAwait(false);
            OutboundLeaseConsumerResult consumerResult = await consumer.RunOnceAsync(
                    options.Headers,
                    options.LeaseOwner,
                    options.LeaseDuration,
                    attemptNumber: 1,
                    retryExpiresAt: now + options.RetryExpiry,
                    cancellationToken)
                .ConfigureAwait(false);

            passes.Add(new LocalFixturePassSummary(
                relayResult.Published,
                relayResult.Completed,
                consumerResult.Status,
                consumerResult.AcknowledgedOutcome,
                consumerResult.BrokerAcknowledged));

            if (consumerResult.BrokerAcknowledged)
            {
                await writer.WriteLineAsync(
                    $"Local fixture dispatch acknowledged: status={consumerResult.Status}, outcome={consumerResult.AcknowledgedOutcome}.")
                    .ConfigureAwait(false);
            }

            if (options.RunOnce)
            {
                break;
            }

            if (!relayResult.Published && consumerResult.Status == OutboundLeaseConsumerStatus.NoLease)
            {
                await Task.Delay(options.PollInterval, cancellationToken).ConfigureAwait(false);
            }
        }

        return passes;
    }

    private static async Task<RouteVersion> LoadAndValidateFakeRouteAsync(
        IDbContextFactory<Postgres.MailerDbContext> contexts,
        LocalFixtureWorkerOptions options,
        CancellationToken cancellationToken)
    {
        await using Postgres.MailerDbContext context = await contexts.CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        RouteVersion? route = await new Postgres.RouteVersionStore(context)
            .FindUsableAsync(options.Scope, options.SenderId, options.RouteVersionId, cancellationToken)
            .ConfigureAwait(false);

        if (route is null)
        {
            throw new InvalidOperationException(
                $"Local fixture worker refused to start: persisted route '{options.RouteVersionId}' was not found or its sender is not verified.");
        }

        if (!route.IsEnabled || route.Verification != RouteVerificationState.Verified)
        {
            throw new InvalidOperationException(
                $"Local fixture worker refused to start: persisted route '{route.Id}' must be enabled and verified.");
        }

        if (!string.Equals(route.TransportKey, RequiredTransportKey, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Local fixture worker refused to start: persisted route '{route.Id}' uses transport key '{route.TransportKey}', not '{RequiredTransportKey}'.");
        }

        if (!string.Equals(route.InstanceId, FakeEmailTransport.DefaultTransportInstanceId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Local fixture worker refused to start: persisted route '{route.Id}' uses instance '{route.InstanceId}', not '{FakeEmailTransport.DefaultTransportInstanceId}'.");
        }

        if (!string.Equals(route.OptionsRef, options.RouteOptionsRef, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Local fixture worker refused to start: persisted route '{route.Id}' options reference '{route.OptionsRef}' does not match configured '{options.RouteOptionsRef}'.");
        }

        if (route.Scope != options.Scope)
        {
            throw new InvalidOperationException(
                $"Local fixture worker refused to start: persisted route '{route.Id}' scope does not match '{options.Scope}'.");
        }

        return route;
    }

    private static void RejectNonFakeOrRemoteSettings(IReadOnlyDictionary<string, string?> settings)
    {
        if (ParseOptionalBool(settings.GetValueOrDefault(TransportRegistration.KeySesMock), TransportRegistration.KeySesMock, defaultValue: false))
        {
            throw new InvalidOperationException("Local fixture worker refuses mock SES settings (Mailer:Ses:Mock=true).");
        }

        if (ParseOptionalBool(settings.GetValueOrDefault(TransportRegistration.KeyNonlocalApproved), TransportRegistration.KeyNonlocalApproved, defaultValue: false))
        {
            throw new InvalidOperationException("Local fixture worker refuses nonlocal approval (Mailer:Transport:NonlocalApproved=true).");
        }

        if (settings.Any(setting => setting.Key.StartsWith(TransportRegistration.KeySesRouteOptionsPrefix, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(setting.Value)))
        {
            throw new InvalidOperationException("Local fixture worker refuses SES route options.");
        }

        foreach (string key in new[]
        {
            TransportRegistration.KeySesRegion,
            "Mailer:Ses:AccessKeyId",
            "Mailer:Ses:SecretAccessKey",
            TransportRegistration.KeySesFromEmailAddress,
            TransportRegistration.KeySesConfigurationSet,
            TransportRegistration.KeySesWorkloadIdentity
        })
        {
            if (!string.IsNullOrWhiteSpace(settings.GetValueOrDefault(key)))
            {
                throw new InvalidOperationException($"Local fixture worker refuses SES configuration key '{key}'.");
            }
        }
    }

    private static string ValidateDisposableLoopbackPostgres(string connectionString)
    {
        NpgsqlConnectionStringBuilder builder;
        try
        {
            builder = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"Local fixture PostgreSQL connection string is invalid: {ex.Message}", ex);
        }

        string host = (builder.Host ?? string.Empty).Trim();
        if (host.Length == 0 || host.Contains(',', StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Local fixture PostgreSQL host must be a single literal loopback IP address (127.0.0.1 or ::1).");
        }

        string unbracketed = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
        if (!IPAddress.TryParse(unbracketed, out IPAddress? ip) || !IPAddress.IsLoopback(ip))
        {
            throw new InvalidOperationException(
                $"Local fixture PostgreSQL host '{host}' is not a literal loopback IP address (127.0.0.1 or ::1).");
        }

        string database = (builder.Database ?? string.Empty).Trim();
        if (database.Length == 0
            || ForbiddenDbNames.Any(name => string.Equals(database, name, StringComparison.OrdinalIgnoreCase))
            || ForbiddenDbFragments.Any(fragment => database.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            || !DisposableDbPrefixes.Any(prefix => database.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"Local fixture PostgreSQL database '{database}' is not an approved disposable fixture database.");
        }

        return database;
    }

    private static void ValidateExistingKeyRing(string keyRingDirectory)
    {
        if (!Directory.Exists(keyRingDirectory) || !Directory.EnumerateFiles(keyRingDirectory, "*.xml").Any())
        {
            throw new InvalidOperationException(
                "Local fixture worker requires an existing Data Protection render key ring directory containing at least one XML key file.");
        }
    }

    private static Scope ParseScope(IReadOnlyDictionary<string, string?> settings)
    {
        string tenant = RequireNonEmpty(settings, KeyTenantId);
        string app = RequireNonEmpty(settings, KeyAppId);
        string stream = RequireNonEmpty(settings, KeyStreamId);

        if (!TenantId.TryCreate(tenant, out TenantId tenantId)
            || !AppId.TryCreate(app, out AppId appId)
            || !StreamId.TryCreate(stream, out StreamId streamId))
        {
            throw new InvalidOperationException("Local fixture scope identifiers (TenantId, AppId, StreamId) are invalid.");
        }

        return Scope.Create(tenantId, appId, streamId);
    }

    private static Guid ParseGuid(IReadOnlyDictionary<string, string?> settings, string key)
    {
        string raw = RequireNonEmpty(settings, key);
        if (!Guid.TryParse(raw, out Guid value) || value == Guid.Empty)
        {
            throw new InvalidOperationException($"{key} must be a non-empty UUID.");
        }

        return value;
    }

    private static RouteVersionId ParseRouteVersionId(IReadOnlyDictionary<string, string?> settings, string key)
    {
        string raw = RequireNonEmpty(settings, key);
        if (!RouteVersionId.TryCreate(raw, out RouteVersionId routeId))
        {
            throw new InvalidOperationException($"{key} is not a valid RouteVersionId.");
        }

        return routeId;
    }

    private static int ParseBoundedInt(
        IReadOnlyDictionary<string, string?> settings,
        string key,
        int min,
        int max,
        bool required,
        int defaultValue)
    {
        string? raw = settings.GetValueOrDefault(key);
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (required)
            {
                throw new InvalidOperationException($"{key} is required.");
            }

            return defaultValue;
        }

        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            || value < min || value > max)
        {
            throw new InvalidOperationException($"{key} must be an integer between {min} and {max}.");
        }

        return value;
    }

    private static bool ParseOptionalBool(string? raw, string key, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        throw new InvalidOperationException($"{key} must be 'true' or 'false'.");
    }

    private static string RequireNonEmpty(IReadOnlyDictionary<string, string?> settings, string key)
    {
        string? value = settings.GetValueOrDefault(key);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{key} is required for local fixture worker mode.");
        }

        return value.Trim();
    }

    private static string ValidateSyntheticAddress(string? raw, string key)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new InvalidOperationException($"{key} is required for local fixture worker mode.");
        }

        string address = raw.Trim();
        if (address.Length > 254
            || address.Any(char.IsWhiteSpace)
            || address.Any(char.IsControl)
            || address.Any(c => c is ',' or ';' or '<' or '>' or '"' or '\\'))
        {
            throw new InvalidOperationException($"{key} must be a single bare synthetic email address.");
        }

        int at = address.IndexOf('@');
        if (at <= 0 || at != address.LastIndexOf('@') || at == address.Length - 1)
        {
            throw new InvalidOperationException($"{key} must contain exactly one '@' separating local part and domain.");
        }

        string domain = address[(at + 1)..];
        if (!IsSyntheticDomain(domain))
        {
            throw new InvalidOperationException($"{key} must use a synthetic domain (example.com/net/org/edu, .test, .invalid, .example, or .localhost).");
        }

        return address;
    }

    private static string ValidateSyntheticDnsDomain(string? raw, string key)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new InvalidOperationException($"{key} is required for local fixture worker mode.");
        }

        string domain = raw.Trim();
        if (Uri.CheckHostName(domain) != UriHostNameType.Dns || !IsSyntheticDomain(domain))
        {
            throw new InvalidOperationException($"{key} must be a valid synthetic DNS domain.");
        }

        return domain;
    }

    private static bool IsSyntheticDomain(string domain)
    {
        string normalized = domain.TrimEnd('.').ToLowerInvariant();
        if (SyntheticDomains.Any(allowed => string.Equals(normalized, allowed, StringComparison.Ordinal)))
        {
            return true;
        }

        return normalized.EndsWith(".invalid", StringComparison.Ordinal)
            || normalized.EndsWith(".localhost", StringComparison.Ordinal)
            || normalized.EndsWith(".example", StringComparison.Ordinal)
            || (normalized.EndsWith(".test", StringComparison.Ordinal) && normalized.Split('.').Length == 2);
    }

    private sealed class PostgresContextFactory(string connectionString) : IDbContextFactory<Postgres.MailerDbContext>
    {
        public Postgres.MailerDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<Postgres.MailerDbContext>()
                .UseNpgsql(connectionString)
                .Options);
    }
}
