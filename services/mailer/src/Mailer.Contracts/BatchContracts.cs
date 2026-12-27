using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Mailer.Contracts;

/// <summary>
/// Conservative batch intake bounds. Every instance validates its own limits so an invalid
/// configuration cannot admit an unbounded batch or oversized per-item keys.
/// </summary>
public sealed record BatchLimits
{
    public const int DefaultMaxItems = 100;

    public const int DefaultMaxItemKeyLength = 128;

    public const int DefaultMaxBatchBytes = 512 * 1024;

    public int MaxItems { get; }

    public int MaxItemKeyLength { get; }

    public int MaxBatchBytes { get; }

    public BatchLimits(
        int maxItems = DefaultMaxItems,
        int maxItemKeyLength = DefaultMaxItemKeyLength,
        int maxBatchBytes = DefaultMaxBatchBytes)
    {
        if (maxItems < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxItems), maxItems, "The batch item cap must be at least one.");
        }

        if (maxItemKeyLength < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxItemKeyLength), maxItemKeyLength, "The item key length cap must be at least one.");
        }

        if (maxBatchBytes < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxBatchBytes), maxBatchBytes, "The batch byte cap must be at least one byte.");
        }

        MaxItems = maxItems;
        MaxItemKeyLength = maxItemKeyLength;
        MaxBatchBytes = maxBatchBytes;
    }

    public static BatchLimits Default { get; } = new();
}

/// <summary>
/// Bounded batch intake request. Each item carries a caller-supplied stable key and a templated
/// <see cref="MessageIntakeDto"/>; raw MIME payloads are never part of this contract.
/// </summary>
public sealed record BatchMessageIntakeDto
{
    public required IList<BatchMessageItemDto> Items { get; init; }

    /// <summary>Optional bounded opaque client reference; never a provider identifier.</summary>
    public string? CorrelationId { get; init; }
}

/// <summary>
/// Single item within a <see cref="BatchMessageIntakeDto"/>, correlated by a stable per-item key.
/// </summary>
public sealed record BatchMessageItemDto
{
    public required string ItemKey { get; init; }

    public required MessageIntakeDto Message { get; init; }
}

/// <summary>Per-item validation/acceptance outcome in a partial-validation batch response.</summary>
public enum BatchItemStatus
{
    Accepted,
    Rejected
}

/// <summary>
/// Partial-validation batch response: reports accepted and rejected items independently using
/// their stable <see cref="BatchItemOutcomeDto.ItemKey"/> without leaking provider details.
/// </summary>
public sealed record BatchMessageResultDto
{
    public required string BatchId { get; init; }

    public required DateTimeOffset ProcessedAt { get; init; }

    public required int AcceptedCount { get; init; }

    public required int RejectedCount { get; init; }

    public required IList<BatchItemOutcomeDto> Results { get; init; }
}

/// <summary>Outcome for one item in a batch, keyed by its stable <see cref="ItemKey"/>.</summary>
public sealed record BatchItemOutcomeDto
{
    public required string ItemKey { get; init; }

    [JsonConverter(typeof(SnakeCaseEnumConverter<BatchItemStatus>))]
    public required BatchItemStatus Status { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MessageAcceptedDto? Accepted { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IList<BatchItemErrorDto>? Errors { get; init; }
}

/// <summary>Structured per-item validation error for rejected batch items.</summary>
public sealed record BatchItemErrorDto
{
    public required string Code { get; init; }

    public required string Message { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Field { get; init; }
}

/// <summary>
/// Contract invariants for bounded batch requests and partial-validation responses.
/// </summary>
public static class BatchContractInvariants
{
    public static void ValidateRequest(BatchMessageIntakeDto request, BatchLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        BatchLimits effectiveLimits = limits ?? BatchLimits.Default;

        if (request.Items is null || request.Items.Count == 0)
        {
            throw new ArgumentException("Batch must contain at least one item.", nameof(request));
        }

        if (request.Items.Count > effectiveLimits.MaxItems)
        {
            throw new ArgumentException(
                $"Batch item count {request.Items.Count} exceeds limit {effectiveLimits.MaxItems}.",
                nameof(request));
        }

        HashSet<string> seenKeys = new(StringComparer.Ordinal);
        for (int i = 0; i < request.Items.Count; i++)
        {
            BatchMessageItemDto item = request.Items[i]
                ?? throw new ArgumentException($"Batch item at index {i} cannot be null.", nameof(request));

            ValidateItemKey(item.ItemKey, effectiveLimits.MaxItemKeyLength, nameof(request));

            if (!seenKeys.Add(item.ItemKey))
            {
                throw new ArgumentException(
                    $"Duplicate batch itemKey '{item.ItemKey}'.",
                    nameof(request));
            }

            if (item.Message is null)
            {
                throw new ArgumentException(
                    $"Batch item '{item.ItemKey}' must include a message.",
                    nameof(request));
            }

            ValidateItemMessage(item.Message, item.ItemKey, nameof(request));
        }
    }

    public static void ValidateResult(BatchMessageResultDto result, BatchLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        BatchLimits effectiveLimits = limits ?? BatchLimits.Default;

        RequireValue(result.BatchId, nameof(result.BatchId));

        if (result.Results is null || result.Results.Count == 0)
        {
            throw new ArgumentException("Batch result must contain at least one item outcome.", nameof(result));
        }

        if (result.Results.Count > effectiveLimits.MaxItems)
        {
            throw new ArgumentException(
                $"Batch result count {result.Results.Count} exceeds limit {effectiveLimits.MaxItems}.",
                nameof(result));
        }

        if (result.AcceptedCount < 0 || result.RejectedCount < 0)
        {
            throw new ArgumentException("AcceptedCount and RejectedCount must be non-negative.", nameof(result));
        }

        if (result.AcceptedCount + result.RejectedCount != result.Results.Count)
        {
            throw new ArgumentException(
                "AcceptedCount + RejectedCount must equal Results.Count.",
                nameof(result));
        }

        int accepted = 0;
        int rejected = 0;
        HashSet<string> seenKeys = new(StringComparer.Ordinal);

        for (int i = 0; i < result.Results.Count; i++)
        {
            BatchItemOutcomeDto outcome = result.Results[i]
                ?? throw new ArgumentException($"Batch outcome at index {i} cannot be null.", nameof(result));

            ValidateItemKey(outcome.ItemKey, effectiveLimits.MaxItemKeyLength, nameof(result));

            if (!seenKeys.Add(outcome.ItemKey))
            {
                throw new ArgumentException(
                    $"Duplicate batch outcome itemKey '{outcome.ItemKey}'.",
                    nameof(result));
            }

            switch (outcome.Status)
            {
                case BatchItemStatus.Accepted:
                    if (outcome.Accepted is null)
                    {
                        throw new ArgumentException(
                            $"Accepted item '{outcome.ItemKey}' must include accepted payload.",
                            nameof(result));
                    }

                    if (outcome.Errors is { Count: > 0 })
                    {
                        throw new ArgumentException(
                            $"Accepted item '{outcome.ItemKey}' must not include errors.",
                            nameof(result));
                    }

                    accepted++;
                    break;

                case BatchItemStatus.Rejected:
                    if (outcome.Accepted is not null)
                    {
                        throw new ArgumentException(
                            $"Rejected item '{outcome.ItemKey}' must not include accepted payload.",
                            nameof(result));
                    }

                    if (outcome.Errors is null || outcome.Errors.Count == 0)
                    {
                        throw new ArgumentException(
                            $"Rejected item '{outcome.ItemKey}' must include at least one error.",
                            nameof(result));
                    }

                    foreach (BatchItemErrorDto error in outcome.Errors)
                    {
                        if (error is null)
                        {
                            throw new ArgumentException(
                                $"Rejected item '{outcome.ItemKey}' contains a null error.",
                                nameof(result));
                        }

                        RequireValue(error.Code, nameof(error.Code));
                        RequireValue(error.Message, nameof(error.Message));
                    }

                    rejected++;
                    break;

                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(result),
                        outcome.Status,
                        $"Unsupported batch item status '{outcome.Status}'.");
            }
        }

        if (accepted != result.AcceptedCount || rejected != result.RejectedCount)
        {
            throw new ArgumentException(
                "Batch result counts do not match the item outcomes.",
                nameof(result));
        }
    }

    private static void ValidateItemKey(string? itemKey, int maxItemKeyLength, string paramName)
    {
        if (string.IsNullOrWhiteSpace(itemKey))
        {
            throw new ArgumentException("itemKey is required.", paramName);
        }

        if (itemKey.Length > maxItemKeyLength)
        {
            throw new ArgumentException(
                $"itemKey '{itemKey}' exceeds max length {maxItemKeyLength}.",
                paramName);
        }
    }

    private static void ValidateItemMessage(MessageIntakeDto message, string itemKey, string paramName)
    {
        if (string.IsNullOrWhiteSpace(message.SenderIdentityId))
        {
            throw new ArgumentException(
                $"Batch item '{itemKey}' requires senderIdentityId.",
                paramName);
        }

        if (string.IsNullOrWhiteSpace(message.TemplateId))
        {
            throw new ArgumentException(
                $"Batch item '{itemKey}' requires templateId.",
                paramName);
        }

        if (message.TemplateVersion < 1)
        {
            throw new ArgumentException(
                $"Batch item '{itemKey}' requires a positive templateVersion.",
                paramName);
        }

        if (message.Recipients is null || message.Recipients.Count == 0)
        {
            throw new ArgumentException(
                $"Batch item '{itemKey}' requires at least one recipient.",
                paramName);
        }
    }

    private static void RequireValue(string? value, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{propertyName} is required.", propertyName);
        }
    }
}
