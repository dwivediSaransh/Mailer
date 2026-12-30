using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0092: provider-neutral public schemas. The neutral core and host public API (Domain, Contracts,
/// Ports, Application, Api, Worker) must contain no AWS/SES/SQS/SendGrid/Postal identifiers, while
/// adapter/infrastructure assemblies may expose provider options and client seams. The versioned
/// contract snapshots (openapi.v1.json, delivery-event.v1.json) must stay neutral and frozen, and a
/// deliberately vendor-specific document must be rejected by the same validator.
/// Local fixture evidence only; no provider, network, or real delivery is exercised.
/// </summary>
public sealed class ArchitectureSchemaTests
{
    private const string SolutionFileName = "Mailer.sln";

    private static readonly string[] CoreAndHostAssemblies =
    [
        "Mailer.Domain",
        "Mailer.Contracts",
        "Mailer.Ports",
        "Mailer.Application",
        "Mailer.Api",
        "Mailer.Worker"
    ];

    private static readonly string[] ProviderAssemblies =
    [
        "Mailer.Infrastructure",
        "Mailer.Persistence.PostgreSql",
        "Mailer.Transport.Fake",
        "Mailer.Transport.Ses"
    ];

    private static readonly string[] AllAssemblies =
        CoreAndHostAssemblies.Concat(ProviderAssemblies).Distinct(StringComparer.Ordinal).ToArray();

    // Identifier-level tokens: a vendor marker is a word segment, so prose such as "responses"
    // (lowercase "ses") or "Session" is not a provider identifier.
    private static readonly Regex VendorIdentifier = new(
        "(?<![A-Za-z0-9])(?:I)?(Amazon|Aws|Ses|Sqs|SendGrid|Postal)(?![a-z])|(?<![A-Za-z0-9])(?:I)?(AWS|SES|SQS)(?![a-z])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // JSON keys/values also use snake_case tokens; the token pattern keeps whole words only, so
    // "responses" (which ends in "ses") is not a false positive.
    private static readonly Regex JsonTokenIdentifier = new(
        "(?<![A-Za-z0-9])(amazon|aws|ses|sqs|sendgrid|postal)(?![A-Za-z0-9])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Frozen public type snapshots for the neutral schema/SDK layer (SHA-256 over sorted full names).
    private const string DomainSnapshot = "cc09d2eda58ea87a2e5a6450f9ef8176875da3cd2c7b9aeeb5f60380373f073d";
    private const string ContractsSnapshot = "7fd2aaa55bce8704f4032438a622e9870dd97550926f1ebe1cc5cb70efa2ff03";
    private const string PortsSnapshot = "41198fdd783a1beea4c4a0d3e17ebd7c906645a988b053f742576f07263cb8f3";

    // These additions must exist without changing the original MLR-0092 schema baselines.
    private static readonly string[] ApprovedDomainAdditions =
    [
        "Mailer.Domain.Billing.ChargeDecision",
        "Mailer.Domain.Billing.OverageMeter",
        "Mailer.Domain.Billing.PriceVersion",
        "Mailer.Domain.Billing.UsageCharge",
        "Mailer.Domain.Consent.ConsentRecord",
        "Mailer.Domain.Consent.ConsentSourceKind",
        "Mailer.Domain.Consent.ConsentStatus",
        "Mailer.Domain.Consent.PreferenceVersion",
        "Mailer.Domain.Customers.CustomerOnboardingMode",
        "Mailer.Domain.Customers.CustomerProject",
        "Mailer.Domain.Customers.CustomerProjectRole",
        "Mailer.Domain.Customers.CustomerProjectState",
        "Mailer.Domain.Customers.CustomerRole",
        "Mailer.Domain.Customers.CustomerRoleStatus",
        "Mailer.Domain.Dispatch.DeadLetterReasonCode",
        "Mailer.Domain.Dispatch.DeadLetterRecord",
        "Mailer.Domain.Suppression.SuppressionReason",
        "Mailer.Domain.Suppression.SuppressionRecord",
        "Mailer.Domain.Suppression.SuppressionScopeKind",
        "Mailer.Domain.Tenancy.DomainChallenge",
        "Mailer.Domain.Tenancy.DomainVerificationStatus",
        "Mailer.Domain.Usage.BillingUnitBasis",
        "Mailer.Domain.Usage.TransportEffort",
        "Mailer.Domain.Usage.TransportUsageFact",
        "Mailer.Domain.Usage.UsageCategory",
        "Mailer.Domain.Usage.UsageFact",
        "Mailer.Domain.Usage.UsageSummary",
    ];

    private static readonly string[] ApprovedContractsAdditions =
    [
        "Mailer.Contracts.BatchContractInvariants",
        "Mailer.Contracts.BatchItemErrorDto",
        "Mailer.Contracts.BatchItemOutcomeDto",
        "Mailer.Contracts.BatchItemStatus",
        "Mailer.Contracts.BatchLimits",
        "Mailer.Contracts.BatchMessageIntakeDto",
        "Mailer.Contracts.BatchMessageItemDto",
        "Mailer.Contracts.BatchMessageResultDto",
        "Mailer.Contracts.SignedWebhookPayload",
        "Mailer.Contracts.WebhookEvent",
        "Mailer.Contracts.WebhookEventInvariants",
        "Mailer.Contracts.WebhookEventSchemaVersion",
        "Mailer.Contracts.WebhookSignatureHeaders",
    ];

    private static readonly HashSet<string> ExpectedDeliveryProperties = new(StringComparer.Ordinal)
    {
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
    };

    [Fact]
    public void Core_and_host_public_api_contains_no_provider_identifiers()
    {
        foreach (string assemblyName in CoreAndHostAssemblies)
        {
            Assembly assembly = LoadAssembly(assemblyName);
            List<string> hits = PublicApiSurface(assembly)
                .Where(surface => VendorIdentifier.IsMatch(surface))
                .Distinct(StringComparer.Ordinal)
                .Take(20)
                .ToList();

            Assert.True(hits.Count == 0,
                $"{assemblyName} public API contains provider identifiers: {string.Join(", ", hits)}.");
        }
    }

    [Fact]
    public void Provider_identifiers_are_confined_to_adapter_and_infrastructure_projects()
    {
        List<string> confined = [];
        foreach (string assemblyName in AllAssemblies)
        {
            Assembly assembly = LoadAssembly(assemblyName);
            foreach (string surface in PublicApiSurface(assembly).Where(s => VendorIdentifier.IsMatch(s)).Distinct(StringComparer.Ordinal))
            {
                if (ProviderAssemblies.Contains(assemblyName, StringComparer.Ordinal))
                {
                    confined.Add(surface);
                }
                else
                {
                    Assert.Fail($"{assemblyName} is not an adapter/infrastructure project but exposes provider identifiers: {surface}.");
                }
            }
        }

        // Positive control: the adapter surface really does expose provider options and seams, so the
        // scan above is not vacuous and provider configuration is allowed where it belongs.
        Assert.Matches(VendorIdentifier, "SesClientOptions");
        Assert.Matches(VendorIdentifier, "AwsSqsQueueClient");
        Assert.Matches(VendorIdentifier, "ISqsQueueClient");
        Assert.Matches(VendorIdentifier, "SendGridOptions");
        Assert.Matches(VendorIdentifier, "PostalAdapter");
        Assert.Matches(VendorIdentifier, "AWSSDK.SQS");

        // And it does not flag ordinary prose or neutral types.
        Assert.DoesNotMatch(VendorIdentifier, "Session");
        Assert.DoesNotMatch(VendorIdentifier, "responses");
        Assert.DoesNotMatch(VendorIdentifier, "messageId");
        Assert.DoesNotMatch(VendorIdentifier, "TransportFactKind");

        Assert.NotEmpty(confined);
        Assert.Contains(confined, surface => surface.Contains("SesClientOptions", StringComparison.Ordinal));
        Assert.Contains(confined, surface => surface.Contains("AwsSqsQueueClient", StringComparison.Ordinal));
    }

    [Fact]
    public void Neutral_core_schema_snapshot_is_stable()
    {
        string[] domainTypes = ExportedTypes("Mailer.Domain").ToArray();
        string[] contractsTypes = ExportedTypes("Mailer.Contracts").ToArray();

        AssertAdditiveSnapshot(domainTypes, ApprovedDomainAdditions, DomainSnapshot, "Mailer.Domain");
        AssertAdditiveSnapshot(contractsTypes, ApprovedContractsAdditions, ContractsSnapshot, "Mailer.Contracts");
        AssertSnapshot(LoadAssembly("Mailer.Ports"), PortsSnapshot);

        // The loaded surface is real: key neutral schema types are present.
        Assert.Contains("Mailer.Contracts.MessageIntakeDto", contractsTypes);
        Assert.Contains("Mailer.Domain.Messages.Message", domainTypes);
        Assert.Contains("Mailer.Ports.IEmailTransport", ExportedTypes("Mailer.Ports"));
        Assert.Contains("Mailer.Application.Intake.MessageIntakeService", ExportedTypes("Mailer.Application"));
    }

    [Fact]
    public void Additive_schema_snapshot_controls_reject_extra_missing_baseline_and_missing_approved_types()
    {
        string[] currentDomainTypes = ExportedTypes("Mailer.Domain").ToArray();

        // 1. Unknown extra type must be rejected (baseline hash mismatch).
        string[] withUnknownExtra = currentDomainTypes.Append("Mailer.Domain.Unapproved.UnexpectedType").ToArray();
        var extraFailure = Assert.Throws<InvalidOperationException>(() =>
            AssertAdditiveSnapshot(withUnknownExtra, ApprovedDomainAdditions, DomainSnapshot, "Mailer.Domain"));
        Assert.Contains("baseline snapshot changed", extraFailure.Message, StringComparison.Ordinal);

        // 2. Missing original baseline type must be rejected (baseline hash mismatch).
        string[] withoutBaselineType = currentDomainTypes
            .Where(name => !string.Equals(name, "Mailer.Domain.Messages.Message", StringComparison.Ordinal))
            .ToArray();
        var missingBaselineFailure = Assert.Throws<InvalidOperationException>(() =>
            AssertAdditiveSnapshot(withoutBaselineType, ApprovedDomainAdditions, DomainSnapshot, "Mailer.Domain"));
        Assert.Contains("baseline snapshot changed", missingBaselineFailure.Message, StringComparison.Ordinal);

        // 3. Missing approved addition must be rejected.
        string[] withoutApprovedAddition = currentDomainTypes
            .Where(name => !string.Equals(name, "Mailer.Domain.Usage.UsageSummary", StringComparison.Ordinal))
            .ToArray();
        var missingApprovedFailure = Assert.Throws<InvalidOperationException>(() =>
            AssertAdditiveSnapshot(withoutApprovedAddition, ApprovedDomainAdditions, DomainSnapshot, "Mailer.Domain"));
        Assert.Contains("Mailer.Domain.Usage.UsageSummary", missingApprovedFailure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Delivered_event_contract_snapshot_is_provider_neutral()
    {
        using JsonDocument document = LoadContract("delivery-event.v1.json");
        JsonElement root = document.RootElement;

        Assert.False(root.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("1", root.GetProperty("properties").GetProperty("schemaVersion").GetProperty("const").GetString());

        JsonElement properties = root.GetProperty("properties");
        Assert.True(ExpectedDeliveryProperties.SetEquals(PropertyNames(properties)),
            $"Delivered-event properties differ from the frozen neutral set: missing={string.Join(",", ExpectedDeliveryProperties.Except(PropertyNames(properties)))}, " +
            $"extra={string.Join(",", PropertyNames(properties).Except(ExpectedDeliveryProperties))}.");

        JsonElement required = root.GetProperty("required");
        Assert.True(ExpectedDeliveryProperties.SetEquals(StringArray(required)),
            $"Delivered-event required list differs from the frozen neutral set.");

        Assert.Empty(FindSchemaViolations(root));
    }

    [Fact]
    public void Openapi_contract_snapshot_is_provider_neutral()
    {
        using JsonDocument document = LoadContract("openapi.v1.json");
        JsonElement root = document.RootElement;

        Assert.Equal("3.1.0", root.GetProperty("openapi").GetString());
        Assert.Equal("1.0.0", root.GetProperty("info").GetProperty("version").GetString());
        Assert.Equal(
            new[] { "/health", "/v1/messages", "/v1/messages/{messageId}" },
            root.GetProperty("paths").EnumerateObject().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray());

        JsonElement schemas = root.GetProperty("components").GetProperty("schemas");
        Assert.Equal(
            new[]
            {
                "HealthStatus",
                "MessageAcceptedDto",
                "MessageIntakeDto",
                "MessageRecipientDto",
                "MessageStatus",
                "MessageStatusDto",
                "ProblemDetails",
                "RecipientStatusDto"
            },
            schemas.EnumerateObject().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray());

        Assert.Equal(
            new[] { "address" },
            schemas.GetProperty("MessageRecipientDto").GetProperty("properties").EnumerateObject().Select(property => property.Name).ToArray());

        Assert.Empty(FindSchemaViolations(root));
    }

    [Fact]
    public void A_deliberately_vendor_specific_schema_is_rejected()
    {
        string path = Path.Combine(FindServicesMailerRoot(), "contracts", "delivery-event.v1.json");
        JsonNode root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))
            ?? throw new InvalidOperationException("Could not parse the delivered-event contract fixture.");

        JsonNode properties = root["properties"]!;
        properties["AmazonSesMessageId"] = new JsonObject { ["type"] = "string" };

        List<string> violations = FindSchemaViolations(JsonDocument.Parse(root.ToJsonString()).RootElement);

        Assert.Contains(violations, violation => violation.EndsWith("AmazonSesMessageId", StringComparison.Ordinal));
        Assert.NotEmpty(violations);
    }

    private static void AssertAdditiveSnapshot(
        IReadOnlyCollection<string> exportedTypes,
        IReadOnlyCollection<string> approvedAdditions,
        string expectedBaselineHash,
        string assemblyName)
    {
        HashSet<string> exportedSet = new(exportedTypes, StringComparer.Ordinal);
        foreach (string approved in approvedAdditions)
        {
            if (!exportedSet.Contains(approved))
            {
                throw new InvalidOperationException(
                    $"Approved additive type '{approved}' is missing from {assemblyName}.");
            }
        }

        string baselinePayload = string.Join('\n', exportedTypes
            .Except(approvedAdditions, StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal));
        string baselineHash = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(baselinePayload))).ToLowerInvariant();

        if (!string.Equals(baselineHash, expectedBaselineHash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{assemblyName} baseline snapshot changed. Expected {expectedBaselineHash}, found {baselineHash}.");
        }
    }

    private static void AssertSnapshot(Assembly assembly, string expectedHash)
    {
        string actual = SnapshotHash(assembly);
        Assert.True(
            string.Equals(actual, expectedHash, StringComparison.Ordinal),
            $"Public type snapshot changed for {assembly.GetName().Name}. Expected {expectedHash}, found {actual}. " +
            "If the change is intentional, review the new public type and update the MLR-0092 snapshot explicitly.");
    }

    private static string SnapshotHash(Assembly assembly)
    {
        string payload = string.Join(
            '\n',
            assembly.GetExportedTypes()
                .Select(type => type.FullName ?? type.Name)
                .OrderBy(name => name, StringComparer.Ordinal));

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private static IEnumerable<string> ExportedTypes(string assemblyName)
    {
        return LoadAssembly(assemblyName).GetExportedTypes().Select(type => type.FullName ?? type.Name);
    }

    private static IEnumerable<string> PublicApiSurface(Assembly assembly)
    {
        string assemblyName = assembly.GetName().Name ?? assembly.GetName().FullName ?? "unknown";

        foreach (Type type in assembly.GetExportedTypes().OrderBy(candidate => candidate.FullName, StringComparer.Ordinal))
        {
            string owner = $"{assemblyName}!{type.FullName ?? type.Name}";
            yield return owner;

            if (type.Namespace is not null)
            {
                foreach (string segment in type.Namespace.Split('.'))
                {
                    yield return $"{assemblyName}!namespace:{segment}";
                }
            }

            yield return $"{assemblyName}!base:{TypeName(type.BaseType)}";
            foreach (Type implemented in type.GetInterfaces())
            {
                yield return $"{assemblyName}!implements:{TypeName(implemented)}";
            }

            foreach (CustomAttributeData attribute in type.GetCustomAttributesData())
            {
                yield return $"{assemblyName}!attribute:{TypeName(attribute.AttributeType)}";
            }

            foreach (MemberInfo member in type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (member is ConstructorInfo)
                {
                    continue;
                }

                yield return $"{owner}!{member.MemberType}:{member.Name}";

                switch (member)
                {
                    case MethodInfo method:
                        yield return $"{owner}!return:{TypeName(method.ReturnType)}";
                        foreach (ParameterInfo parameter in method.GetParameters())
                        {
                            yield return $"{owner}!param:{TypeName(parameter.ParameterType)}";
                        }

                        foreach (Type generic in method.GetGenericArguments())
                        {
                            yield return $"{owner}!generic:{generic.Name}";
                        }

                        break;
                    case PropertyInfo property:
                        yield return $"{owner}!type:{TypeName(property.PropertyType)}";
                        break;
                    case FieldInfo field:
                        yield return $"{owner}!type:{TypeName(field.FieldType)}";
                        break;
                    case EventInfo @event:
                        yield return $"{owner}!type:{TypeName(@event.EventHandlerType)}";
                        break;
                }

                foreach (CustomAttributeData attribute in member.GetCustomAttributesData())
                {
                    yield return $"{owner}!attribute:{TypeName(attribute.AttributeType)}";
                }
            }
        }
    }

    private static HashSet<string> PropertyNames(JsonElement element)
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            names.Add(property.Name);
        }

        return names;
    }

    private static HashSet<string> StringArray(JsonElement element)
    {
        HashSet<string> values = new(StringComparer.Ordinal);
        foreach (JsonElement item in element.EnumerateArray())
        {
            values.Add(item.GetString()!);
        }

        return values;
    }

    private static string TypeName(Type? type) => type is null ? "null" : type.FullName ?? type.Name;

    private static Assembly LoadAssembly(string name)
    {
        try
        {
            return Assembly.Load(name);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"Could not load the {name} assembly for the schema scan.", exception);
        }
    }

    private static JsonDocument LoadContract(string fileName)
    {
        string path = Path.Combine(FindServicesMailerRoot(), "contracts", fileName);
        Assert.True(File.Exists(path), $"Missing contract snapshot: {path}");
        return JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
    }

    private static string FindServicesMailerRoot()
    {
        for (DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, SolutionFileName))
                && Directory.Exists(Path.Combine(directory.FullName, "contracts")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException(
            $"Could not locate a directory containing {SolutionFileName} and contracts/ from {AppContext.BaseDirectory}.");
    }

    private static List<string> FindSchemaViolations(JsonElement root)
    {
        List<string> violations = [];
        Walk(root, "$", violations);
        return violations;
    }

    private static void Walk(JsonElement element, string path, List<string> violations)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (VendorIdentifier.IsMatch(property.Name) || JsonTokenIdentifier.IsMatch(property.Name))
                    {
                        violations.Add($"{path}.{property.Name}");
                    }

                    Walk(property.Value, $"{path}.{property.Name}", violations);
                }

                break;
            case JsonValueKind.Array:
                int index = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    Walk(item, $"{path}[{index}]", violations);
                    index++;
                }

                break;
            case JsonValueKind.String:
                string? value = element.GetString();
                if (value is not null && (VendorIdentifier.IsMatch(value) || JsonTokenIdentifier.IsMatch(value)))
                {
                    violations.Add($"{path} = \"{value}\"");
                }

                break;
        }
    }
}