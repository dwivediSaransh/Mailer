using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Mailer.Contracts;
using Xunit;

namespace Mailer.Tests;

public sealed class BatchContractTests
{
    private static readonly JsonSerializerOptions ApiJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly DateTimeOffset FixtureTimestamp = DateTimeOffset.Parse(
        "2027-01-15T09:30:00.0000000+00:00",
        CultureInfo.InvariantCulture,
        DateTimeStyles.RoundtripKind);

    private static MessageIntakeDto CreateValidMessage(string recipient = "dev-recipient@example.invalid") => new()
    {
        SenderIdentityId = "synthetic-sender",
        Recipients = [new MessageRecipientDto { Address = recipient }],
        TemplateId = "account-notice",
        TemplateVersion = 3,
        Variables = new Dictionary<string, string> { ["displayName"] = "Test" },
        ExpiresAt = FixtureTimestamp,
        CorrelationId = "batch-item-corr-001"
    };

    private static BatchMessageIntakeDto CreateValidBatch(int count = 2)
    {
        var items = new List<BatchMessageItemDto>(count);
        for (int i = 0; i < count; i++)
        {
            items.Add(new BatchMessageItemDto
            {
                ItemKey = $"item-{i + 1:D3}",
                Message = CreateValidMessage($"recipient-{i + 1}@example.invalid")
            });
        }

        return new BatchMessageIntakeDto
        {
            Items = items,
            CorrelationId = "batch-corr-001"
        };
    }

    [Fact]
    public void Batch_limits_enforce_positive_bounds_and_provide_conservative_defaults()
    {
        Assert.Equal(100, BatchLimits.Default.MaxItems);
        Assert.Equal(128, BatchLimits.Default.MaxItemKeyLength);
        Assert.Equal(512 * 1024, BatchLimits.Default.MaxBatchBytes);

        Assert.Throws<ArgumentOutOfRangeException>(() => new BatchLimits(maxItems: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BatchLimits(maxItemKeyLength: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BatchLimits(maxBatchBytes: 0));
    }

    [Fact]
    public void Batch_request_round_trip_preserves_stable_item_keys_and_excludes_raw_mime()
    {
        BatchMessageIntakeDto request = CreateValidBatch(2);

        string json = JsonSerializer.Serialize(request, ApiJson);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        Assert.Equal("batch-corr-001", root.GetProperty("correlationId").GetString());
        JsonElement items = root.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal("item-001", items[0].GetProperty("itemKey").GetString());
        Assert.Equal("item-002", items[1].GetProperty("itemKey").GetString());
        AssertNoRawMimeOrProviderFields(root);

        BatchMessageIntakeDto restored = JsonSerializer.Deserialize<BatchMessageIntakeDto>(json, ApiJson)!;
        Assert.Equal("item-001", restored.Items[0].ItemKey);
        Assert.Equal("item-002", restored.Items[1].ItemKey);
        BatchContractInvariants.ValidateRequest(restored);
    }

    [Fact]
    public void Batch_contract_types_do_not_expose_raw_mime_properties()
    {
        Type[] contractTypes =
        [
            typeof(BatchMessageIntakeDto),
            typeof(BatchMessageItemDto),
            typeof(MessageIntakeDto),
            typeof(BatchMessageResultDto),
            typeof(BatchItemOutcomeDto),
            typeof(BatchItemErrorDto)
        ];

        string[] forbiddenTerms = ["mime", "raw", "html", "body", "attachment"];

        foreach (Type type in contractTypes)
        {
            foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                foreach (string term in forbiddenTerms)
                {
                    Assert.False(
                        property.Name.Contains(term, StringComparison.OrdinalIgnoreCase),
                        $"Forbidden raw/MIME property '{property.Name}' found on {type.Name}.");
                }
            }
        }
    }

    [Fact]
    public void Batch_request_rejects_empty_oversized_duplicate_and_overlong_item_keys()
    {
        var emptyBatch = new BatchMessageIntakeDto { Items = [] };
        Assert.Throws<ArgumentException>(() => BatchContractInvariants.ValidateRequest(emptyBatch));

        var smallLimit = new BatchLimits(maxItems: 2, maxItemKeyLength: 10);
        BatchMessageIntakeDto overCap = CreateValidBatch(3);
        Assert.Throws<ArgumentException>(() => BatchContractInvariants.ValidateRequest(overCap, smallLimit));

        var duplicateKeys = new BatchMessageIntakeDto
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "dup-key", Message = CreateValidMessage() },
                new BatchMessageItemDto { ItemKey = "dup-key", Message = CreateValidMessage() }
            ]
        };
        Assert.Throws<ArgumentException>(() => BatchContractInvariants.ValidateRequest(duplicateKeys));

        var overlongKey = new BatchMessageIntakeDto
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = new string('k', 11), Message = CreateValidMessage() }
            ]
        };
        Assert.Throws<ArgumentException>(() => BatchContractInvariants.ValidateRequest(overlongKey, smallLimit));

        var blankKey = new BatchMessageIntakeDto
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "   ", Message = CreateValidMessage() }
            ]
        };
        Assert.Throws<ArgumentException>(() => BatchContractInvariants.ValidateRequest(blankKey));
    }

    [Fact]
    public void Partial_validation_response_serializes_accepted_and_rejected_items_by_stable_key()
    {
        BatchMessageResultDto result = new()
        {
            BatchId = "bat_01J8Z3K4Q5R6S7T8V9W0X1Y2",
            ProcessedAt = FixtureTimestamp,
            AcceptedCount = 1,
            RejectedCount = 1,
            Results =
            [
                new BatchItemOutcomeDto
                {
                    ItemKey = "item-001",
                    Status = BatchItemStatus.Accepted,
                    Accepted = new MessageAcceptedDto
                    {
                        MessageId = "msg_01J8Z3K4Q5R6S7T8V9W0X1Y2",
                        Status = "queued",
                        RecipientIds = ["rcp_01J8Z3K4Q5R6S7T8V9W0X1Y2"],
                        AcceptedAt = FixtureTimestamp
                    }
                },
                new BatchItemOutcomeDto
                {
                    ItemKey = "item-002",
                    Status = BatchItemStatus.Rejected,
                    Errors =
                    [
                        new BatchItemErrorDto
                        {
                            Code = "invalid_recipient",
                            Message = "Recipient address is invalid.",
                            Field = "recipients[0].address"
                        }
                    ]
                }
            ]
        };

        BatchContractInvariants.ValidateResult(result);

        string json = JsonSerializer.Serialize(result, ApiJson);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        Assert.Equal("bat_01J8Z3K4Q5R6S7T8V9W0X1Y2", root.GetProperty("batchId").GetString());
        Assert.Equal(1, root.GetProperty("acceptedCount").GetInt32());
        Assert.Equal(1, root.GetProperty("rejectedCount").GetInt32());

        JsonElement results = root.GetProperty("results");
        Assert.Equal("item-001", results[0].GetProperty("itemKey").GetString());
        Assert.Equal("accepted", results[0].GetProperty("status").GetString());
        Assert.False(results[0].TryGetProperty("errors", out _));

        Assert.Equal("item-002", results[1].GetProperty("itemKey").GetString());
        Assert.Equal("rejected", results[1].GetProperty("status").GetString());
        Assert.False(results[1].TryGetProperty("accepted", out _));
        Assert.Equal("invalid_recipient", results[1].GetProperty("errors")[0].GetProperty("code").GetString());

        AssertNoRawMimeOrProviderFields(root);

        BatchMessageResultDto restored = JsonSerializer.Deserialize<BatchMessageResultDto>(json, ApiJson)!;
        BatchContractInvariants.ValidateResult(restored);
        Assert.Equal(BatchItemStatus.Accepted, restored.Results[0].Status);
        Assert.Equal(BatchItemStatus.Rejected, restored.Results[1].Status);
    }

    [Fact]
    public void Batch_result_invariants_reject_mismatched_counts_or_inconsistent_item_states()
    {
        var mismatchedCounts = new BatchMessageResultDto
        {
            BatchId = "bat_001",
            ProcessedAt = FixtureTimestamp,
            AcceptedCount = 2,
            RejectedCount = 0,
            Results =
            [
                new BatchItemOutcomeDto
                {
                    ItemKey = "item-001",
                    Status = BatchItemStatus.Accepted,
                    Accepted = new MessageAcceptedDto
                    {
                        MessageId = "msg_001",
                        Status = "queued",
                        RecipientIds = ["rcp_001"],
                        AcceptedAt = FixtureTimestamp
                    }
                }
            ]
        };
        Assert.Throws<ArgumentException>(() => BatchContractInvariants.ValidateResult(mismatchedCounts));

        var rejectedWithoutErrors = new BatchMessageResultDto
        {
            BatchId = "bat_002",
            ProcessedAt = FixtureTimestamp,
            AcceptedCount = 0,
            RejectedCount = 1,
            Results =
            [
                new BatchItemOutcomeDto
                {
                    ItemKey = "item-001",
                    Status = BatchItemStatus.Rejected
                }
            ]
        };
        Assert.Throws<ArgumentException>(() => BatchContractInvariants.ValidateResult(rejectedWithoutErrors));

        var acceptedWithoutPayload = new BatchMessageResultDto
        {
            BatchId = "bat_003",
            ProcessedAt = FixtureTimestamp,
            AcceptedCount = 1,
            RejectedCount = 0,
            Results =
            [
                new BatchItemOutcomeDto
                {
                    ItemKey = "item-001",
                    Status = BatchItemStatus.Accepted
                }
            ]
        };
        Assert.Throws<ArgumentException>(() => BatchContractInvariants.ValidateResult(acceptedWithoutPayload));
    }

    private static void AssertNoRawMimeOrProviderFields(JsonElement element)
    {
        foreach (JsonProperty property in element.EnumerateObject())
        {
            string name = property.Name;
            Assert.False(
                name.Contains("mime", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("raw", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("provider", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("receipt", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("attempt", StringComparison.OrdinalIgnoreCase),
                $"Forbidden raw/MIME/provider field leaked into batch DTO: {name}");

            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                AssertNoRawMimeOrProviderFields(property.Value);
            }
            else if (property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in property.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        AssertNoRawMimeOrProviderFields(item);
                    }
                }
            }
        }
    }
}
