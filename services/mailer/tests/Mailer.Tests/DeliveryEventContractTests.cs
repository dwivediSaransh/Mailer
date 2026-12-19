using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Mailer.Contracts;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused contract tests for the normalized delivery event schema and DTOs.
/// Local fixture evidence only; no live provider, SES or real recipient is used.
/// </summary>
public sealed class DeliveryEventContractTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly string[] RequiredFields =
    [
        "eventId",
        "schemaVersion",
        "tenantId",
        "messageId",
        "recipientId",
        "attemptId",
        "routeVersionId",
        "type",
        "occurredAt",
        "observedAt",
        "provenanceClass",
        "sourceNamespace",
        "sourceEventId",
        "quarantined",
        "quarantineReason",
        "rawEventRef"
    ];

    private static readonly string[] EventTypes =
    [
        "queued",
        "leased",
        "accepted_by_transport",
        "not_accepted_transient",
        "not_accepted_permanent",
        "policy_blocked",
        "unknown",
        "remote_accepted",
        "delay",
        "bounce",
        "complaint"
    ];

    private static readonly string[] QuarantineReasons =
    [
        "unmatched_correlation",
        "unknown_source_namespace",
        "malformed_event",
        "duplicate_rejection"
    ];

    private static readonly DateTimeOffset OccurredAt = DateTimeOffset.Parse(
        "2026-12-19T16:00:00Z",
        null,
        System.Globalization.DateTimeStyles.RoundtripKind);

    private static readonly DateTimeOffset ObservedAt = DateTimeOffset.Parse(
        "2026-12-19T16:00:03Z",
        null,
        System.Globalization.DateTimeStyles.RoundtripKind);

    [Fact]
    public void Schema_document_declares_required_fields_provenance_and_the_remote_acceptance_boundary()
    {
        using JsonDocument document = LoadSchema();
        JsonElement root = document.RootElement;

        Assert.Equal(
            "https://json-schema.org/draft/2020-12/schema",
            root.GetProperty("$schema").GetString());
        Assert.Equal("object", root.GetProperty("type").GetString());
        Assert.Equal("1", root.GetProperty("properties").GetProperty("schemaVersion").GetProperty("const").GetString());

        JsonElement properties = root.GetProperty("properties");
        string[] required = root.GetProperty("required").EnumerateArray().Select(value => value.GetString()!).ToArray();
        foreach (string field in RequiredFields)
        {
            Assert.Contains(field, required);
            Assert.True(properties.TryGetProperty(field, out _), $"Schema is missing property '{field}'.");
        }

        string[] schemaTypes = properties.GetProperty("type").GetProperty("enum")
            .EnumerateArray()
            .Select(value => value.GetString()!)
            .ToArray();
        foreach (string expected in EventTypes)
        {
            Assert.Contains(expected, schemaTypes);
        }

        Assert.DoesNotContain(
            schemaTypes,
            value => value.Contains("inbox", StringComparison.Ordinal)
                  || value.Contains("delivered", StringComparison.Ordinal));

        string[] provenance = properties.GetProperty("provenanceClass").GetProperty("enum")
            .EnumerateArray()
            .Select(value => value.GetString()!)
            .ToArray();
        Assert.Contains("server_observed", provenance);
        Assert.Contains("transport_remote", provenance);

        string?[] quarantineReasons = properties.GetProperty("quarantineReason").GetProperty("enum")
            .EnumerateArray()
            .Select(value => value.GetString())
            .ToArray();
        Assert.Contains(quarantineReasons, value => value is null);
        foreach (string reason in QuarantineReasons)
        {
            Assert.Contains(reason, quarantineReasons);
        }

        Assert.Equal(4, root.GetProperty("allOf").EnumerateArray().Count());

        JsonElement attemptBranch = root.GetProperty("allOf").EnumerateArray()
            .Select(branch => (Branch: branch, Index: 0))
            .First(candidate => candidate.Branch.GetProperty("then").GetProperty("properties")
                .TryGetProperty("attemptId", out _))
            .Branch;
        Assert.Equal("accepted_by_transport", attemptBranch.GetProperty("if").GetProperty("properties")
            .GetProperty("type").GetProperty("enum")[0].GetString());
        Assert.Equal("string", attemptBranch.GetProperty("then").GetProperty("properties")
            .GetProperty("attemptId").GetProperty("type").GetString());

        JsonElement quarantineBranch = root.GetProperty("allOf").EnumerateArray()
            .Select(branch => (Branch: branch, HasReason: branch.GetProperty("then").TryGetProperty("required", out JsonElement required)
                && required.EnumerateArray().Any(item => item.GetString() == "quarantineReason")))
            .First(candidate => candidate.HasReason)
            .Branch;
        Assert.True(quarantineBranch.GetProperty("if").GetProperty("properties")
            .GetProperty("quarantined").GetProperty("const").GetBoolean());

        AssertNoPropertyContaining(root, "inbox");
        AssertNoPropertyContaining(root, "delivered");
    }

    [Fact]
    public void Event_round_trips_with_internal_ids_and_separate_occurred_and_observed_times()
    {
        DeliveryEvent deliveryEvent = AcceptedTransportEvent();
        DeliveryEventInvariants.Validate(deliveryEvent);

        string json = JsonSerializer.Serialize(deliveryEvent, JsonOptions);
        DeliveryEvent roundTripped = JsonSerializer.Deserialize<DeliveryEvent>(json, JsonOptions)!;

        Assert.Equal(deliveryEvent, roundTripped);
        Assert.Equal("evt_01J8Z3K4Q5R6S7T8V9W0X1Y2", roundTripped.EventId);
        Assert.Equal("tenant_vision", roundTripped.TenantId);
        Assert.Equal("msg_01J8Z3K4Q5R6S7T8V9W0X1Y2", roundTripped.MessageId);
        Assert.Equal("rcp_01J8Z3K4Q5R6S7T8V9W0X1Y2", roundTripped.RecipientId);
        Assert.Equal("atm_01J8Z3K4Q5R6S7T8V9W0X1Y2", roundTripped.AttemptId);
        Assert.Equal("route_v1", roundTripped.RouteVersionId);
        Assert.Equal(DeliveryEventType.AcceptedByTransport, roundTripped.Type);
        Assert.Equal(DeliveryProvenanceClass.ServerObserved, roundTripped.ProvenanceClass);
        Assert.Equal(OccurredAt, roundTripped.OccurredAt);
        Assert.Equal(ObservedAt, roundTripped.ObservedAt);
        Assert.NotEqual(OccurredAt, roundTripped.ObservedAt);
        Assert.False(roundTripped.Quarantined);
        Assert.Null(roundTripped.QuarantineReason);
        Assert.Null(roundTripped.RawEventRef);

        Assert.False(Guid.TryParse(roundTripped.MessageId, out _));
        Assert.False(Guid.TryParse(roundTripped.EventId, out _));
        string joined = string.Join(
            "|",
            roundTripped.EventId,
            roundTripped.TenantId,
            roundTripped.MessageId,
            roundTripped.RecipientId,
            roundTripped.AttemptId);
        Assert.DoesNotContain("@", joined, StringComparison.Ordinal);

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        Assert.Equal("accepted_by_transport", root.GetProperty("type").GetString());
        Assert.Equal("server_observed", root.GetProperty("provenanceClass").GetString());
        Assert.Equal(OccurredAt, root.GetProperty("occurredAt").GetDateTimeOffset());
        Assert.Equal(ObservedAt, root.GetProperty("observedAt").GetDateTimeOffset());
        Assert.False(root.GetProperty("quarantined").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("quarantineReason").ValueKind);
    }

    [Fact]
    public void Remote_acceptance_is_reported_as_remote_and_never_as_inbox_delivery()
    {
        DeliveryEvent remote = RemoteAcceptedEvent();
        DeliveryEventInvariants.Validate(remote);

        Assert.True(DeliveryEventFacts.IsRemoteAcceptance(remote));
        Assert.True(DeliveryEventFacts.IsTrustedFact(remote));
        Assert.False(DeliveryEventFacts.IsSubmissionOutcome(remote));

        string json = JsonSerializer.Serialize(remote, JsonOptions);
        using JsonDocument document = JsonDocument.Parse(json);
        AssertNoKeyContaining(document.RootElement, "inbox");
        AssertNoKeyContaining(document.RootElement, "delivered");

        DeliveryEvent mislabeled = remote with
        {
            ProvenanceClass = DeliveryProvenanceClass.ServerObserved
        };

        Assert.False(DeliveryEventFacts.IsRemoteAcceptance(mislabeled));
        Assert.Throws<ArgumentException>(() => DeliveryEventInvariants.Validate(mislabeled));
    }

    [Fact]
    public void Quarantined_unknown_event_is_evidence_only_and_is_deduplicated()
    {
        DeliveryEvent quarantined = QuarantinedUnmatchedBounce();
        DeliveryEventInvariants.Validate(quarantined);

        Assert.True(quarantined.Quarantined);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, quarantined.QuarantineReason);
        Assert.False(DeliveryEventFacts.IsTrustedFact(quarantined));
        Assert.False(DeliveryEventFacts.IsRemoteAcceptance(quarantined));

        string json = JsonSerializer.Serialize(quarantined, JsonOptions);
        DeliveryEvent roundTripped = JsonSerializer.Deserialize<DeliveryEvent>(json, JsonOptions)!;
        Assert.Equal(quarantined, roundTripped);
        Assert.True(roundTripped.Quarantined);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, roundTripped.QuarantineReason);

        var deduplicator = new DeliveryEventDeduplicator();
        Assert.True(deduplicator.TryAdd(quarantined));
        Assert.False(deduplicator.TryAdd(quarantined with { EventId = "evt_quarantine_002" }));
        Assert.Equal(1, deduplicator.Count);
    }

    [Fact]
    public void Malformed_unknown_and_inconsistent_events_are_rejected()
    {
        string validJson = JsonSerializer.Serialize(AcceptedTransportEvent(), JsonOptions);

        string missingEventId = validJson.Replace(
            "\"eventId\":\"evt_01J8Z3K4Q5R6S7T8V9W0X1Y2\",",
            string.Empty);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DeliveryEvent>(missingEventId, JsonOptions));

        string unknownType = validJson.Replace(
            "\"type\":\"accepted_by_transport\"",
            "\"type\":\"provider_bounced\"");
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DeliveryEvent>(unknownType, JsonOptions));

        DeliveryEvent earlierObservation = AcceptedTransportEvent() with
        {
            ObservedAt = OccurredAt.AddMinutes(-1)
        };
        Assert.Throws<ArgumentException>(() => DeliveryEventInvariants.Validate(earlierObservation));

        DeliveryEvent quarantinedWithoutReason = AcceptedTransportEvent() with
        {
            Quarantined = true,
            QuarantineReason = null
        };
        Assert.Throws<ArgumentException>(() => DeliveryEventInvariants.Validate(quarantinedWithoutReason));

        DeliveryEvent reasonWithoutQuarantine = AcceptedTransportEvent() with
        {
            QuarantineReason = DeliveryQuarantineReasons.MalformedEvent
        };
        Assert.Throws<ArgumentException>(() => DeliveryEventInvariants.Validate(reasonWithoutQuarantine));
    }

    [Fact]
    public void Submission_outcomes_require_an_attempt_and_are_not_remote_facts()
    {
        DeliveryEvent withoutAttempt = AcceptedTransportEvent() with { AttemptId = null };
        Assert.Throws<ArgumentException>(() => DeliveryEventInvariants.Validate(withoutAttempt));

        DeliveryEvent withAttempt = AcceptedTransportEvent();
        DeliveryEventInvariants.Validate(withAttempt);

        Assert.True(DeliveryEventFacts.IsSubmissionOutcome(withAttempt));
        Assert.False(DeliveryEventFacts.IsRemoteFact(withAttempt));
        Assert.True(DeliveryEventFacts.IsTrustedFact(withAttempt));
    }

    [Fact]
    public void Dedupe_uses_source_namespace_plus_source_event_id()
    {
        var deduplicator = new DeliveryEventDeduplicator();
        DeliveryEvent first = AcceptedTransportEvent();
        DeliveryEvent sameNamespaceDuplicate = first with { EventId = "evt_002" };
        DeliveryEvent otherNamespace = first with
        {
            EventId = "evt_003",
            SourceNamespace = "server:other-worker"
        };

        Assert.True(deduplicator.TryAdd(first));
        Assert.False(deduplicator.TryAdd(sameNamespaceDuplicate));
        Assert.True(deduplicator.TryAdd(otherNamespace));
        Assert.Equal(2, deduplicator.Count);
    }

    private static DeliveryEvent AcceptedTransportEvent() => new()
    {
        EventId = "evt_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        TenantId = "tenant_vision",
        MessageId = "msg_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        RecipientId = "rcp_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        AttemptId = "atm_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        RouteVersionId = "route_v1",
        Type = DeliveryEventType.AcceptedByTransport,
        OccurredAt = OccurredAt,
        ObservedAt = ObservedAt,
        ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
        SourceNamespace = "server:local-worker",
        SourceEventId = "srv_001",
        Quarantined = false,
        QuarantineReason = null,
        RawEventRef = null
    };

    private static DeliveryEvent RemoteAcceptedEvent() => new()
    {
        EventId = "evt_01J8Z3K4Q5R6S7T8V9W0X1Y3",
        TenantId = "tenant_vision",
        MessageId = "msg_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        RecipientId = "rcp_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        AttemptId = "atm_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        RouteVersionId = "route_v1",
        Type = DeliveryEventType.RemoteAccepted,
        OccurredAt = DateTimeOffset.Parse(
            "2026-12-19T16:01:00Z",
            null,
            System.Globalization.DateTimeStyles.RoundtripKind),
        ObservedAt = DateTimeOffset.Parse(
            "2026-12-19T16:01:02Z",
            null,
            System.Globalization.DateTimeStyles.RoundtripKind),
        ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
        SourceNamespace = "provider:transport-instance-1",
        SourceEventId = "provider-event-001",
        Quarantined = false,
        QuarantineReason = null,
        RawEventRef = null
    };

    private static DeliveryEvent QuarantinedUnmatchedBounce() => new()
    {
        EventId = "evt_quarantine_001",
        TenantId = "tenant_vision",
        MessageId = "msg_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        RecipientId = "rcp_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        AttemptId = "atm_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        RouteVersionId = "route_v1",
        Type = DeliveryEventType.Bounce,
        OccurredAt = DateTimeOffset.Parse(
            "2026-12-19T16:10:00Z",
            null,
            System.Globalization.DateTimeStyles.RoundtripKind),
        ObservedAt = DateTimeOffset.Parse(
            "2026-12-19T16:10:05Z",
            null,
            System.Globalization.DateTimeStyles.RoundtripKind),
        ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
        SourceNamespace = "provider:feedback-instance",
        SourceEventId = "fb_001",
        Quarantined = true,
        QuarantineReason = DeliveryQuarantineReasons.UnmatchedCorrelation,
        RawEventRef = "raw://quarantine/fb_001"
    };

    private static JsonDocument LoadSchema()
    {
        string path = Path.Combine(
            FindRepositoryRoot(),
            "services",
            "mailer",
            "contracts",
            "delivery-event.v1.json");

        return JsonDocument.Parse(File.ReadAllText(path));
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);

        for (int depth = 0; directory is not null && depth < 10; depth++, directory = directory.Parent)
        {
            string candidate = Path.Combine(
                directory.FullName,
                "services",
                "mailer",
                "contracts",
                "delivery-event.v1.json");

            if (File.Exists(candidate))
            {
                return directory.FullName;
            }
        }

        throw new FileNotFoundException(
            "Could not locate services/mailer/contracts/delivery-event.v1.json from the test output.");
    }

    private static void AssertNoKeyContaining(JsonElement element, string fragment)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    Assert.False(
                        property.Name.Contains(fragment, StringComparison.OrdinalIgnoreCase),
                        $"Forbidden key '{property.Name}' contains '{fragment}'.");
                    AssertNoKeyContaining(property.Value, fragment);
                }

                break;

            case JsonValueKind.Array:
                int index = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    AssertNoKeyContaining(item, fragment);
                    index++;
                }

                break;
        }
    }

    private static void AssertNoPropertyContaining(JsonElement element, string fragment)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            Assert.False(
                property.Name.Contains(fragment, StringComparison.OrdinalIgnoreCase),
                $"Forbidden schema property '{property.Name}' contains '{fragment}'.");
            AssertNoPropertyContaining(property.Value, fragment);
        }
    }
}