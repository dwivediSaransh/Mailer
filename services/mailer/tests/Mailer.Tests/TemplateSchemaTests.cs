using Mailer.Application.Templates;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Templates;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for the pure template variable/schema validator (MLR-0067). Local fixture only:
/// no database, transport, recipient, remote fetch or real template content is used. Every
/// assertion pins one rule - placeholders must be declared, required variables must be present,
/// supplied keys must be declared, values must match their declared type, lengths are bounded by
/// the declaration and the shared message ceiling, and malformed placeholders are rejected.
/// </summary>
public sealed class TemplateSchemaTests
{
    private const string TemplateId = "welcome_email";
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 21, 3, 15, 0, TimeSpan.Zero);

    private static Scope TenantScope() => Scope.Create(
        TenantId.Create("tenant_local_fixture"),
        AppId.Create("app_local_fixture"),
        StreamId.Create("stream_local_fixture"));

    private static TemplateVersion Draft(string content, out TemplateDefinition definition)
    {
        definition = TemplateDefinition.Create(TemplateId, TenantScope(), CreatedAt);
        return TemplateVersion.CreateDraft(definition, 1, content, CreatedAt);
    }

    private static TemplateVariableSchema StandardSchema() => TemplateVariableSchema.Create(new[]
    {
        TemplateVariableDefinition.Create("Name", TemplateVariableType.String, true, 64),
        TemplateVariableDefinition.Create("OrderId", TemplateVariableType.String, true, 64),
        TemplateVariableDefinition.Create("Total", TemplateVariableType.Number, true, 32),
        TemplateVariableDefinition.Create("At", TemplateVariableType.DateTime, true, 64),
        TemplateVariableDefinition.Create("Coupon", TemplateVariableType.String, false, 32),
    });

    private static Dictionary<string, string> StandardValues() => new(StringComparer.Ordinal)
    {
        ["Name"] = "Ada",
        ["OrderId"] = "ORD-1",
        ["Total"] = "12.50",
        ["At"] = "2026-12-21T03:15:00Z",
    };

    private static TemplateVersion ValidDraft(out TemplateDefinition definition) =>
        Draft("Hello {{Name}}, order {{OrderId}} totals {{Total}} at {{At}}.", out definition);

    private static TemplateVariableIssue Single(
        TemplateVariableValidationResult result,
        TemplateVariableIssueCode code)
    {
        var issue = Assert.Single(result.Issues);
        Assert.Equal(code, issue.Code);
        return issue;
    }

    [Fact]
    public void Valid_Content_Values_And_Schema_Are_Accepted()
    {
        var result = TemplateVariableValidator.Validate(
            ValidDraft(out _),
            StandardSchema(),
            StandardValues());

        Assert.True(result.IsValid);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public void Missing_Required_Variable_Is_Reported_As_Missing()
    {
        var values = StandardValues();
        values.Remove("Name");

        var result = TemplateVariableValidator.Validate(ValidDraft(out _), StandardSchema(), values);

        var issue = Single(result, TemplateVariableIssueCode.Missing);
        Assert.Equal("Name", issue.Variable);
    }

    [Fact]
    public void Missing_Optional_Variable_Is_Accepted()
    {
        var values = StandardValues();

        var result = TemplateVariableValidator.Validate(ValidDraft(out _), StandardSchema(), values);

        Assert.True(result.IsValid);
    }

    [Fact]
    public void Supplied_Key_Not_In_Schema_Is_Reported_As_Unknown()
    {
        var values = StandardValues();
        values["Extra"] = "not-declared";

        var result = TemplateVariableValidator.Validate(ValidDraft(out _), StandardSchema(), values);

        var issue = Single(result, TemplateVariableIssueCode.Unknown);
        Assert.Equal("Extra", issue.Variable);
    }

    [Fact]
    public void Placeholder_Not_In_Schema_Is_Reported_As_Unknown()
    {
        var result = TemplateVariableValidator.Validate(
            Draft("Hello {{Name}} and {{Ghost}}", out _),
            StandardSchema(),
            StandardValues());

        var issue = Single(result, TemplateVariableIssueCode.Unknown);
        Assert.Equal("Ghost", issue.Variable);
    }

    [Fact]
    public void Number_Type_Mismatch_Is_Reported()
    {
        var values = StandardValues();
        values["Total"] = "not-a-number";

        var result = TemplateVariableValidator.Validate(ValidDraft(out _), StandardSchema(), values);

        var issue = Single(result, TemplateVariableIssueCode.TypeMismatch);
        Assert.Equal("Total", issue.Variable);
    }

    [Fact]
    public void Boolean_And_DateTime_Type_Mismatches_Are_Reported()
    {
        var schema = TemplateVariableSchema.Create(new[]
        {
            TemplateVariableDefinition.Create("Active", TemplateVariableType.Boolean, true, 16),
            TemplateVariableDefinition.Create("When", TemplateVariableType.DateTime, true, 64),
        });

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Active"] = "yes",
            ["When"] = "not-a-date",
        };

        var result = TemplateVariableValidator.Validate(
            Draft("{{Active}} {{When}}", out _),
            schema,
            values);

        Assert.Equal(2, result.Issues.Count);
        Assert.All(result.Issues, issue => Assert.Equal(TemplateVariableIssueCode.TypeMismatch, issue.Code));
        Assert.Contains(result.Issues, issue => issue.Variable == "Active");
        Assert.Contains(result.Issues, issue => issue.Variable == "When");
    }

    [Fact]
    public void Boolean_Accepts_Literal_True_And_False_Case_Insensitively()
    {
        var schema = TemplateVariableSchema.Create(new[]
        {
            TemplateVariableDefinition.Create("Active", TemplateVariableType.Boolean, true, 16),
        });

        foreach (string value in new[] { "true", "FALSE", "TrUe" })
        {
            var result = TemplateVariableValidator.Validate(
                Draft("{{Active}}", out _),
                schema,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["Active"] = value });

            Assert.True(result.IsValid, $"expected '{value}' to be a valid boolean");
        }
    }

    [Fact]
    public void Schema_Length_Limit_Is_Enforced()
    {
        var schema = TemplateVariableSchema.Create(new[]
        {
            TemplateVariableDefinition.Create("Name", TemplateVariableType.String, true, 8),
        });

        var result = TemplateVariableValidator.Validate(
            Draft("{{Name}}", out _),
            schema,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Name"] = "too-long-name" });

        var issue = Single(result, TemplateVariableIssueCode.TooLong);
        Assert.Equal("Name", issue.Variable);
    }

    [Fact]
    public void Shared_Message_Ceiling_Is_Enforced_Even_When_Declaration_Is_Larger()
    {
        var schema = TemplateVariableSchema.Create(new[]
        {
            TemplateVariableDefinition.Create("Name", TemplateVariableType.String, true, TemplateVariableDefinition.MaxValueLength),
        });

        var result = TemplateVariableValidator.Validate(
            Draft("{{Name}}", out _),
            schema,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Name"] = new string('a', TemplateVariableDefinition.MaxValueLength + 1),
            });

        var issue = Single(result, TemplateVariableIssueCode.TooLong);
        Assert.Equal("Name", issue.Variable);
    }

    [Fact]
    public void Unclosed_Placeholder_Is_Reported_As_Malformed()
    {
        var result = TemplateVariableValidator.Validate(
            Draft("Hello {{Name", out _),
            TemplateVariableSchema.Empty,
            new Dictionary<string, string>());

        var issue = Single(result, TemplateVariableIssueCode.MalformedPlaceholder);
        Assert.Equal(string.Empty, issue.Variable);
    }

    [Fact]
    public void Malformed_Placeholder_With_Inner_Braces_Is_Reported_As_Malformed()
    {
        var result = TemplateVariableValidator.Validate(
            Draft("Hello {{Na{{me}}}}", out _),
            TemplateVariableSchema.Empty,
            new Dictionary<string, string>());

        var issue = Single(result, TemplateVariableIssueCode.MalformedPlaceholder);
        Assert.Equal("Na{{me", issue.Variable);
    }

    [Fact]
    public void Single_Braces_Are_Literal_Text_Not_Placeholders()
    {
        var result = TemplateVariableValidator.Validate(
            Draft("Width: {100px}; color: red", out _),
            TemplateVariableSchema.Empty,
            new Dictionary<string, string>());

        Assert.True(result.IsValid);
    }

    [Fact]
    public void Empty_Schema_With_No_Placeholders_Is_Valid()
    {
        var result = TemplateVariableValidator.Validate(
            Draft("Plain text", out _),
            TemplateVariableSchema.Empty,
            new Dictionary<string, string>());

        Assert.True(result.IsValid);
    }

    [Fact]
    public void Schema_Rejects_Duplicate_Names()
    {
        var first = TemplateVariableDefinition.Create("Name", TemplateVariableType.String, true, 16);
        var duplicate = TemplateVariableDefinition.Create("Name", TemplateVariableType.String, false, 16);

        Assert.False(TemplateVariableSchema.TryCreate(new[] { first, duplicate }, out _));
    }

    [Fact]
    public void Schema_Rejects_Invalid_Declarations()
    {
        Assert.False(TemplateVariableDefinition.TryCreate("-bad", TemplateVariableType.String, true, 16, out _));
        Assert.False(TemplateVariableDefinition.TryCreate("has space", TemplateVariableType.String, true, 16, out _));
        Assert.False(TemplateVariableDefinition.TryCreate("Name", TemplateVariableType.String, true, 0, out _));
        Assert.False(TemplateVariableDefinition.TryCreate("Name", TemplateVariableType.String, true, TemplateVariableDefinition.MaxValueLength + 1, out _));
        Assert.False(TemplateVariableDefinition.TryCreate("Name", (TemplateVariableType)99, true, 16, out _));
    }

    [Fact]
    public void Validator_Null_Arguments_Throw()
    {
        var version = ValidDraft(out _);

        Assert.Throws<ArgumentNullException>(() =>
            TemplateVariableValidator.Validate(null!, StandardSchema(), StandardValues()));
        Assert.Throws<ArgumentNullException>(() =>
            TemplateVariableValidator.Validate(version, null!, StandardValues()));
        Assert.Throws<ArgumentNullException>(() =>
            TemplateVariableValidator.Validate(version, StandardSchema(), null!));
    }
}