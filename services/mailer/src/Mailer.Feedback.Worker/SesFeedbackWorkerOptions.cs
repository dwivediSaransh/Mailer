using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Infrastructure;
using Mailer.Transport.Ses;
using Npgsql;

namespace Mailer.Feedback.Worker;

/// <summary>
/// Validated configuration for the standalone SES feedback worker.
/// Enforces the ECS contract (<c>Mailer__Feedback__*</c>), pins account/region/queue/topic/scope,
/// requires PostgreSQL TLS in non-local mode, and keeps the live provider route disabled at release.
/// </summary>
public sealed partial record SesFeedbackWorkerOptions
{
    public const string SectionPrefix = "Mailer:Feedback:";
    public const int DefaultWaitTimeSeconds = 20;
    public const int MaxWaitTimeSeconds = 20;
    public const int DefaultMaxNumberOfMessages = 10;
    public const int MaxBatchMessages = 10;
    public const int DefaultVisibilityTimeoutSeconds = 60;
    public const int MaxVisibilityTimeoutSeconds = 43_200;
    public const int DefaultAckRetryAttempts = 3;
    public const int MaxAckRetryAttempts = 5;

    private const int MaxNamespaceLength = 256;

    private SesFeedbackWorkerOptions(
        RuntimeMode runtimeMode,
        bool liveProviderRouteEnabled,
        string region,
        string queueUrl,
        string accountId,
        string queueName,
        string expectedQueueArn,
        string topicArn,
        string configurationSet,
        string tenantId,
        string appId,
        string streamId,
        string routeVersionId,
        string handoffNamespace,
        string callbackNamespace,
        string connectionString,
        int waitTimeSeconds,
        int maxNumberOfMessages,
        int visibilityTimeoutSeconds,
        int ackRetryAttempts)
    {
        RuntimeMode = runtimeMode;
        LiveProviderRouteEnabled = liveProviderRouteEnabled;
        Region = region;
        QueueUrl = queueUrl;
        AccountId = accountId;
        QueueName = queueName;
        ExpectedQueueArn = expectedQueueArn;
        TopicArn = topicArn;
        ConfigurationSet = configurationSet;
        TenantId = tenantId;
        AppId = appId;
        StreamId = streamId;
        RouteVersionId = routeVersionId;
        HandoffNamespace = handoffNamespace;
        CallbackNamespace = callbackNamespace;
        ConnectionString = connectionString;
        WaitTimeSeconds = waitTimeSeconds;
        MaxNumberOfMessages = maxNumberOfMessages;
        VisibilityTimeoutSeconds = visibilityTimeoutSeconds;
        AckRetryAttempts = ackRetryAttempts;
    }

    public RuntimeMode RuntimeMode { get; }
    public bool LiveProviderRouteEnabled { get; }
    public string Region { get; }
    public string QueueUrl { get; }
    public string AccountId { get; }
    public string QueueName { get; }
    public string ExpectedQueueArn { get; }
    public string TopicArn { get; }
    public string ConfigurationSet { get; }
    public string TenantId { get; }
    public string AppId { get; }
    public string StreamId { get; }
    public string RouteVersionId { get; }
    public string HandoffNamespace { get; }
    public string CallbackNamespace { get; }
    public string ConnectionString { get; }
    public int WaitTimeSeconds { get; }
    public int MaxNumberOfMessages { get; }
    public int VisibilityTimeoutSeconds { get; }
    public int AckRetryAttempts { get; }

    /// <summary>
    /// Parses and validates all feedback worker settings before any AWS or database client is created.
    /// </summary>
    public static SesFeedbackWorkerOptions Parse(IReadOnlyDictionary<string, string?> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        RuntimeMode runtimeMode = ParseRuntimeMode(settings);
        bool liveProviderRouteEnabled = ParseBool(
            GetOptional(settings, "LiveProviderRouteEnabled"),
            defaultValue: false,
            "LiveProviderRouteEnabled");

        string region = RequireToken(settings, "Region", 64);
        if (!AwsRegionRegex().IsMatch(region))
        {
            throw new InvalidOperationException("Mailer:Feedback:Region must be a valid AWS region identifier.");
        }

        string queueUrl = RequireValue(settings, "QueueUrl", 2048);
        (string accountId, string queueName) = ParseAndValidateQueueUrl(queueUrl, region, runtimeMode);
        string expectedQueueArn = $"arn:aws:sqs:{region}:{accountId}:{queueName}";

        string topicArn = RequireToken(settings, "TopicArn", SesSnsNotificationReaderOptions.MaxTopicArnLength);
        ValidateTopicArn(topicArn, region, accountId);

        string configurationSet = RequireToken(settings, "ConfigurationSet", 256);

        string tenantIdValue = RequireToken(settings, "TenantId", 128);
        string appIdValue = RequireToken(settings, "AppId", 128);
        string streamIdValue = RequireToken(settings, "StreamId", 128);
        string routeVersionIdValue = RequireToken(settings, "RouteVersionId", 128);

        // Validate domain scope and route version identifiers upfront.
        _ = Domain.Tenancy.TenantId.Create(tenantIdValue);
        _ = Domain.Tenancy.AppId.Create(appIdValue);
        _ = Domain.Tenancy.StreamId.Create(streamIdValue);
        _ = Domain.Routing.RouteVersionId.Create(routeVersionIdValue);

        string handoffNamespace = RequireToken(settings, "HandoffNamespace", MaxNamespaceLength);
        string callbackNamespace = RequireToken(settings, "CallbackNamespace", MaxNamespaceLength);
        if (string.Equals(handoffNamespace, callbackNamespace, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Mailer:Feedback:HandoffNamespace and Mailer:Feedback:CallbackNamespace must be distinct.");
        }

        // Validate reader options upfront (configuration set, topic ARN, callback namespace).
        _ = new SesSnsNotificationReaderOptions(topicArn, configurationSet, callbackNamespace);

        string connectionString = RequireValue(settings, "ConnectionString", 4096);
        ValidateConnectionString(connectionString, runtimeMode);

        int waitTimeSeconds = ParseBoundedInt(
            GetOptional(settings, "WaitTimeSeconds"),
            DefaultWaitTimeSeconds,
            1,
            MaxWaitTimeSeconds,
            "WaitTimeSeconds");

        int maxNumberOfMessages = ParseBoundedInt(
            GetOptional(settings, "MaxNumberOfMessages"),
            DefaultMaxNumberOfMessages,
            1,
            MaxBatchMessages,
            "MaxNumberOfMessages");

        int visibilityTimeoutSeconds = ParseBoundedInt(
            GetOptional(settings, "VisibilityTimeoutSeconds"),
            DefaultVisibilityTimeoutSeconds,
            1,
            MaxVisibilityTimeoutSeconds,
            "VisibilityTimeoutSeconds");

        int ackRetryAttempts = ParseBoundedInt(
            GetOptional(settings, "AckRetryAttempts"),
            DefaultAckRetryAttempts,
            1,
            MaxAckRetryAttempts,
            "AckRetryAttempts");

        return new SesFeedbackWorkerOptions(
            runtimeMode,
            liveProviderRouteEnabled,
            region,
            queueUrl,
            accountId,
            queueName,
            expectedQueueArn,
            topicArn,
            configurationSet,
            tenantIdValue,
            appIdValue,
            streamIdValue,
            routeVersionIdValue,
            handoffNamespace,
            callbackNamespace,
            connectionString,
            waitTimeSeconds,
            maxNumberOfMessages,
            visibilityTimeoutSeconds,
            ackRetryAttempts);
    }

    public SesSnsNotificationReaderOptions CreateReaderOptions() =>
        new(TopicArn, ConfigurationSet, CallbackNamespace);

    public RouteVersion CreateRouteVersion()
    {
        var scope = Scope.Create(
            Domain.Tenancy.TenantId.Create(TenantId),
            Domain.Tenancy.AppId.Create(AppId),
            Domain.Tenancy.StreamId.Create(StreamId));

        var identity = SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "ses-feedback-scope");

        return RouteVersion.Create(
            Domain.Routing.RouteVersionId.Create(RouteVersionId),
            scope,
            identity,
            transportKey: "ses-feedback",
            instanceId: Region,
            secretRef: "aws-default-chain",
            optionsRef: ConfigurationSet,
            limits: RouteLimits.Create(1, 1024),
            verification: RouteVerificationState.Verified,
            isEnabled: false);
    }

    private static RuntimeMode ParseRuntimeMode(IReadOnlyDictionary<string, string?> settings)
    {
        string? raw = GetOptional(settings, "RuntimeMode");
        if (string.IsNullOrWhiteSpace(raw) && settings.TryGetValue("Mailer:RuntimeMode", out string? rootMode))
        {
            raw = rootMode;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return RuntimeMode.Local;
        }

        if (string.Equals(raw.Trim(), "Local", StringComparison.OrdinalIgnoreCase))
        {
            return RuntimeMode.Local;
        }

        if (string.Equals(raw.Trim(), "Remote", StringComparison.OrdinalIgnoreCase))
        {
            return RuntimeMode.Remote;
        }

        throw new InvalidOperationException("Mailer:Feedback:RuntimeMode must be Local or Remote.");
    }

    private static (string AccountId, string QueueName) ParseAndValidateQueueUrl(
        string queueUrl,
        string expectedRegion,
        RuntimeMode runtimeMode)
    {
        if (!Uri.TryCreate(queueUrl, UriKind.Absolute, out Uri? uri)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidOperationException("Mailer:Feedback:QueueUrl must be a clean absolute URI.");
        }

        if (runtimeMode == RuntimeMode.Remote)
        {
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Mailer:Feedback:QueueUrl must use HTTPS in Remote mode.");
            }

            string expectedHost = $"sqs.{expectedRegion}.amazonaws.com";
            if (!string.Equals(uri.Host, expectedHost, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Mailer:Feedback:QueueUrl host must match pinned regional SQS endpoint '{expectedHost}'.");
            }
        }
        else
        {
            bool isHttpsRegional =
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && string.Equals(uri.Host, $"sqs.{expectedRegion}.amazonaws.com", StringComparison.OrdinalIgnoreCase);

            bool isLoopback =
                (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                && (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                    || (IPAddress.TryParse(uri.Host, out IPAddress? ip) && IPAddress.IsLoopback(ip)));

            if (!isHttpsRegional && !isLoopback)
            {
                throw new InvalidOperationException(
                    "Mailer:Feedback:QueueUrl in Local mode must be a loopback URL or the pinned regional SQS HTTPS URL.");
            }
        }

        string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2 || !AwsAccountIdRegex().IsMatch(segments[0]) || string.IsNullOrWhiteSpace(segments[1]))
        {
            throw new InvalidOperationException(
                "Mailer:Feedback:QueueUrl path must be '/<12-digit-account-id>/<queue-name>'.");
        }

        return (segments[0], segments[1]);
    }

    private static void ValidateTopicArn(string topicArn, string expectedRegion, string expectedAccountId)
    {
        string[] parts = topicArn.Split(':');
        if (parts.Length != 6
            || !string.Equals(parts[0], "arn", StringComparison.Ordinal)
            || !string.Equals(parts[1], "aws", StringComparison.Ordinal)
            || !string.Equals(parts[2], "sns", StringComparison.Ordinal)
            || !string.Equals(parts[3], expectedRegion, StringComparison.Ordinal)
            || !string.Equals(parts[4], expectedAccountId, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(parts[5]))
        {
            throw new InvalidOperationException(
                $"Mailer:Feedback:TopicArn must match pinned SNS topic 'arn:aws:sns:{expectedRegion}:{expectedAccountId}:<topic-name>'.");
        }
    }

    private static void ValidateConnectionString(string connectionString, RuntimeMode runtimeMode)
    {
        NpgsqlConnectionStringBuilder builder;
        try
        {
            builder = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw new InvalidOperationException("Mailer:Feedback:ConnectionString is not a valid PostgreSQL connection string.", ex);
        }

        if (string.IsNullOrWhiteSpace(builder.Host) || string.IsNullOrWhiteSpace(builder.Database))
        {
            throw new InvalidOperationException("Mailer:Feedback:ConnectionString must specify Host and Database.");
        }

        bool tlsRequired = builder.SslMode is SslMode.Require or SslMode.VerifyCA or SslMode.VerifyFull;
        if (runtimeMode == RuntimeMode.Remote)
        {
            if (!tlsRequired)
            {
                throw new InvalidOperationException(
                    "Mailer:Feedback:ConnectionString must require TLS (SslMode=Require, VerifyCA, or VerifyFull) in non-local mode.");
            }
        }
        else if (!tlsRequired && !IsLoopbackHost(builder.Host))
        {
            throw new InvalidOperationException(
                "Mailer:Feedback:ConnectionString must require TLS for non-loopback PostgreSQL hosts.");
        }
    }

    private static bool IsLoopbackHost(string host)
    {
        string trimmed = host.Trim();
        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(trimmed, out IPAddress? ip) && IPAddress.IsLoopback(ip);
    }

    private static string? GetOptional(IReadOnlyDictionary<string, string?> settings, string key) =>
        settings.TryGetValue(SectionPrefix + key, out string? value) ? value : null;

    private static string RequireValue(IReadOnlyDictionary<string, string?> settings, string key, int maxLength)
    {
        string? value = GetOptional(settings, key);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{SectionPrefix}{key} is required.");
        }

        string trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            throw new InvalidOperationException($"{SectionPrefix}{key} exceeds maximum length {maxLength}.");
        }

        return trimmed;
    }

    private static string RequireToken(IReadOnlyDictionary<string, string?> settings, string key, int maxLength)
    {
        string value = RequireValue(settings, key, maxLength);
        if (value.Any(char.IsWhiteSpace) || value.Any(char.IsControl))
        {
            throw new InvalidOperationException($"{SectionPrefix}{key} must not contain whitespace or control characters.");
        }

        return value;
    }

    private static bool ParseBool(string? raw, bool defaultValue, string key)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        if (bool.TryParse(raw.Trim(), out bool parsed))
        {
            return parsed;
        }

        throw new InvalidOperationException($"{SectionPrefix}{key} must be a boolean.");
    }

    private static int ParseBoundedInt(string? raw, int defaultValue, int min, int max, string key)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            || parsed < min
            || parsed > max)
        {
            throw new InvalidOperationException($"{SectionPrefix}{key} must be an integer between {min} and {max}.");
        }

        return parsed;
    }

    [GeneratedRegex("^[a-z]{2}-[a-z]+-\\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex AwsRegionRegex();

    [GeneratedRegex("^\\d{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex AwsAccountIdRegex();
}
