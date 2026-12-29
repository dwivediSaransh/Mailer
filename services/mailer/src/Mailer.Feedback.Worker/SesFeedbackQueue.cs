using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Amazon;
using Amazon.SQS;
using Amazon.SQS.Model;
using Mailer.Infrastructure;

namespace Mailer.Feedback.Worker;

/// <summary>
/// One SQS message received by the feedback worker.
/// </summary>
public sealed record SesFeedbackQueueMessage(
    string MessageId,
    string ReceiptHandle,
    string Body,
    int ApproximateReceiveCount);

/// <summary>
/// Mockable receipt and queue-policy adapter for the SES feedback SQS queue.
/// </summary>
public interface ISesFeedbackQueue
{
    Task VerifyExclusiveSnsPolicyAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<SesFeedbackQueueMessage>> ReceiveAsync(CancellationToken cancellationToken);

    Task AcknowledgeAsync(string receiptHandle, CancellationToken cancellationToken);
}

/// <summary>
/// AWSSDK.SQS-backed feedback queue adapter. Enforces bounded long polling, pinned queue ARN,
/// and exclusive SNS publisher policy verification before polling or using production credentials.
/// </summary>
public sealed class AwsSesFeedbackQueue : ISesFeedbackQueue, IDisposable
{
    private readonly IAmazonSQS _sqs;
    private readonly SesFeedbackWorkerOptions _options;
    private readonly bool _ownsClient;
    private bool _disposed;

    /// <summary>
    /// Wraps an injected <see cref="IAmazonSQS"/> client; the caller retains ownership and disposal responsibility.
    /// </summary>
    public AwsSesFeedbackQueue(IAmazonSQS sqs, SesFeedbackWorkerOptions options)
        : this(sqs, options, ownsClient: false)
    {
    }

    private AwsSesFeedbackQueue(IAmazonSQS sqs, SesFeedbackWorkerOptions options, bool ownsClient)
    {
        _sqs = sqs ?? throw new ArgumentNullException(nameof(sqs));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _ownsClient = ownsClient;
    }

    /// <summary>
    /// Creates an <see cref="AwsSesFeedbackQueue"/> owning a default <see cref="AmazonSQSClient"/>
    /// after enforcing the Remote and live-provider startup guard.
    /// </summary>
    public static AwsSesFeedbackQueue CreateDefault(SesFeedbackWorkerOptions options) =>
        CreateDefault(options, CreateDefaultSqsClient);

    /// <summary>
    /// Creates an <see cref="AwsSesFeedbackQueue"/> owning a client produced by
    /// <paramref name="clientFactory"/> after enforcing the Remote and live-provider startup guard.
    /// </summary>
    public static AwsSesFeedbackQueue CreateDefault(
        SesFeedbackWorkerOptions options,
        Func<SesFeedbackWorkerOptions, IAmazonSQS> clientFactory)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clientFactory);

        EnsureDefaultClientAllowed(options);
        IAmazonSQS sqs = clientFactory(options);
        return new AwsSesFeedbackQueue(sqs, options, ownsClient: true);
    }

    /// <summary>
    /// Creates a real <see cref="AmazonSQSClient"/> using the standard AWS credential chain.
    /// Refuses construction when in Local mode or when the live provider route is disabled.
    /// </summary>
    public static IAmazonSQS CreateDefaultSqsClient(SesFeedbackWorkerOptions options)
    {
        EnsureDefaultClientAllowed(options);
        return new AmazonSQSClient(RegionEndpoint.GetBySystemName(options.Region));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsClient)
        {
            _sqs.Dispose();
        }
    }

    private static void EnsureDefaultClientAllowed(SesFeedbackWorkerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.RuntimeMode != RuntimeMode.Remote || !options.LiveProviderRouteEnabled)
        {
            throw new InvalidOperationException(
                "Refusing to create production AWS SQS client while in Local mode or while LiveProviderRouteEnabled is false.");
        }
    }

    public async Task VerifyExclusiveSnsPolicyAsync(CancellationToken cancellationToken)
    {
        var request = new GetQueueAttributesRequest
        {
            QueueUrl = _options.QueueUrl,
            AttributeNames = ["QueueArn", "Policy"]
        };

        GetQueueAttributesResponse response = await _sqs.GetQueueAttributesAsync(request, cancellationToken)
            .ConfigureAwait(false);

        if (response.Attributes is null
            || !response.Attributes.TryGetValue("QueueArn", out string? queueArn)
            || !string.Equals(queueArn, _options.ExpectedQueueArn, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"SQS QueueArn does not match pinned queue '{_options.ExpectedQueueArn}'.");
        }

        if (!response.Attributes.TryGetValue("Policy", out string? policyJson)
            || string.IsNullOrWhiteSpace(policyJson))
        {
            throw new InvalidOperationException("SQS queue is missing the required exclusive SNS policy.");
        }

        ValidateExclusiveSnsPolicy(policyJson, _options.ExpectedQueueArn, _options.TopicArn, _options.AccountId);
    }

    public async Task<IReadOnlyList<SesFeedbackQueueMessage>> ReceiveAsync(CancellationToken cancellationToken)
    {
        var request = new ReceiveMessageRequest
        {
            QueueUrl = _options.QueueUrl,
            MaxNumberOfMessages = _options.MaxNumberOfMessages,
            WaitTimeSeconds = _options.WaitTimeSeconds,
            VisibilityTimeout = _options.VisibilityTimeoutSeconds,
            MessageSystemAttributeNames = ["ApproximateReceiveCount"]
        };

        ReceiveMessageResponse response = await _sqs.ReceiveMessageAsync(request, cancellationToken)
            .ConfigureAwait(false);

        if (response.Messages is null || response.Messages.Count == 0)
        {
            return [];
        }

        var result = new List<SesFeedbackQueueMessage>(response.Messages.Count);
        foreach (Message message in response.Messages)
        {
            if (string.IsNullOrWhiteSpace(message.MessageId)
                || string.IsNullOrWhiteSpace(message.ReceiptHandle)
                || message.Body is null)
            {
                throw new InvalidOperationException("SQS returned an incomplete feedback message.");
            }

            int receiveCount = 1;
            if (message.Attributes is not null
                && message.Attributes.TryGetValue("ApproximateReceiveCount", out string? rawCount)
                && int.TryParse(rawCount, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCount)
                && parsedCount > 0)
            {
                receiveCount = parsedCount;
            }

            result.Add(new SesFeedbackQueueMessage(
                message.MessageId,
                message.ReceiptHandle,
                message.Body,
                receiveCount));
        }

        return result;
    }

    public async Task AcknowledgeAsync(string receiptHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(receiptHandle))
        {
            throw new ArgumentException("Receipt handle is required.", nameof(receiptHandle));
        }

        var request = new DeleteMessageRequest
        {
            QueueUrl = _options.QueueUrl,
            ReceiptHandle = receiptHandle
        };

        await _sqs.DeleteMessageAsync(request, cancellationToken).ConfigureAwait(false);
    }

    internal static void ValidateExclusiveSnsPolicy(
        string policyJson,
        string expectedQueueArn,
        string expectedTopicArn,
        string expectedAccountId)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(policyJson);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("SQS queue policy is not valid JSON.", ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("Statement", out JsonElement statements)
                || statements.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("SQS queue policy must contain a Statement array.");
            }

            bool foundValidSnsAllow = false;

            foreach (JsonElement statement in statements.EnumerateArray())
            {
                if (statement.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidOperationException("SQS queue policy contains a non-object statement.");
                }

                string? effect = statement.TryGetProperty("Effect", out JsonElement effectEl) && effectEl.ValueKind == JsonValueKind.String
                    ? effectEl.GetString()
                    : null;

                if (string.Equals(effect, "Deny", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.Equals(effect, "Allow", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("SQS queue policy statement has an unsupported Effect.");
                }

                if (!IsExclusiveSnsServicePrincipal(statement)
                    || !IsSendMessageOnlyAction(statement)
                    || !MatchesExpectedResource(statement, expectedQueueArn)
                    || !HasExclusiveTopicCondition(statement, expectedTopicArn, expectedAccountId))
                {
                    throw new InvalidOperationException(
                        "SQS queue policy allows a publisher or action outside the exclusive pinned SNS topic.");
                }

                foundValidSnsAllow = true;
            }

            if (!foundValidSnsAllow)
            {
                throw new InvalidOperationException(
                    "SQS queue policy does not grant exclusive sqs:SendMessage permission to the pinned SNS topic.");
            }
        }
    }

    private static bool IsExclusiveSnsServicePrincipal(JsonElement statement)
    {
        if (!statement.TryGetProperty("Principal", out JsonElement principal)
            || principal.ValueKind != JsonValueKind.Object
            || principal.EnumerateObject().Count() != 1
            || !principal.TryGetProperty("Service", out JsonElement service))
        {
            return false;
        }

        return service.ValueKind == JsonValueKind.String
            && string.Equals(service.GetString(), "sns.amazonaws.com", StringComparison.Ordinal);
    }

    private static bool IsSendMessageOnlyAction(JsonElement statement)
    {
        if (!statement.TryGetProperty("Action", out JsonElement action))
        {
            return false;
        }

        if (action.ValueKind == JsonValueKind.String)
        {
            return string.Equals(action.GetString(), "sqs:SendMessage", StringComparison.OrdinalIgnoreCase);
        }

        if (action.ValueKind == JsonValueKind.Array)
        {
            List<JsonElement> items = action.EnumerateArray().ToList();
            return items.Count == 1
                && items[0].ValueKind == JsonValueKind.String
                && string.Equals(items[0].GetString(), "sqs:SendMessage", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool MatchesExpectedResource(JsonElement statement, string expectedQueueArn)
    {
        if (!statement.TryGetProperty("Resource", out JsonElement resource))
        {
            return false;
        }

        if (resource.ValueKind == JsonValueKind.String)
        {
            return string.Equals(resource.GetString(), expectedQueueArn, StringComparison.Ordinal);
        }

        if (resource.ValueKind == JsonValueKind.Array)
        {
            List<JsonElement> items = resource.EnumerateArray().ToList();
            return items.Count == 1
                && items[0].ValueKind == JsonValueKind.String
                && string.Equals(items[0].GetString(), expectedQueueArn, StringComparison.Ordinal);
        }

        return false;
    }

    private static bool HasExclusiveTopicCondition(
        JsonElement statement,
        string expectedTopicArn,
        string expectedAccountId)
    {
        if (!statement.TryGetProperty("Condition", out JsonElement condition)
            || condition.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        bool matchedSourceArn = false;
        foreach (JsonProperty op in condition.EnumerateObject())
        {
            if (op.Value.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (string.Equals(op.Name, "ArnEquals", StringComparison.Ordinal)
                || string.Equals(op.Name, "ArnLike", StringComparison.Ordinal))
            {
                if (op.Value.TryGetProperty("aws:SourceArn", out JsonElement sourceArn)
                    && sourceArn.ValueKind == JsonValueKind.String
                    && string.Equals(sourceArn.GetString(), expectedTopicArn, StringComparison.Ordinal))
                {
                    matchedSourceArn = true;
                }
                else
                {
                    return false;
                }
            }
            else if (string.Equals(op.Name, "StringEquals", StringComparison.Ordinal))
            {
                if (op.Value.TryGetProperty("aws:SourceAccount", out JsonElement sourceAccount)
                    && (sourceAccount.ValueKind != JsonValueKind.String
                        || !string.Equals(sourceAccount.GetString(), expectedAccountId, StringComparison.Ordinal)))
                {
                    return false;
                }
            }
        }

        return matchedSourceArn;
    }
}
