using System;
using System.Collections.Generic;
using Mailer.Application.Templates;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Templates;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for the safe template renderer (MLR-0068). Local fixture only: no database,
/// transport, recipient, remote fetch or real template content is used. Every assertion pins one
/// rule - escaping, determinism, single-pass substitution, type validation, missing values and
/// rejection of unsafe URI schemes.
/// </summary>
public sealed class TemplateRendererTests
{
    private const string TemplateId = "welcome_email";

    private static Scope TenantScope() => Scope.Create(
        TenantId.Create("tenant_local_fixture"),
        AppId.Create("app_local_fixture"),
        StreamId.Create("stream_local_fixture"));

    private static TemplateVersion Draft(string content, out TemplateDefinition definition)
    {
        definition = TemplateDefinition.Create(TemplateId, TenantScope(), new DateTimeOffset(2026, 12, 21, 3, 15, 0, TimeSpan.Zero));
        return TemplateVersion.CreateDraft(definition, 1, content, new DateTimeOffset(2026, 12, 21, 3, 15, 0, TimeSpan.Zero));
    }

    private static TemplateVariableSchema Schema() => TemplateVariableSchema.Create(new[]
    {
        TemplateVariableDefinition.Create("Name", TemplateVariableType.String, true, 64),
        TemplateVariableDefinition.Create("Code", TemplateVariableType.String, false, 32),
        TemplateVariableDefinition.Create("Total", TemplateVariableType.Number, true, 32),
        TemplateVariableDefinition.Create("Active", TemplateVariableType.Boolean, true, 8),
        TemplateVariableDefinition.Create("At", TemplateVariableType.DateTime, true, 64),
    });

    private static Dictionary<string, string> Values() => new(StringComparer.Ordinal)
    {
        ["Name"] = "Ada",
        ["Total"] = "12.50",
        ["Active"] = "false",
        ["At"] = "2026-12-21T03:15:00Z",
    };

    private static TemplateVersion ValidDraft(out TemplateDefinition definition)
    {
        string content = "Hello {{Name}}, order total {{Total}} ({{Active}}) at {{At}}.";
        return Draft(content, out definition);
    }

    private static TemplateRenderException SingleRenderException(Func<string> render)
    {
        var exception = Assert.Throws<TemplateRenderException>(render);
        return exception;
    }

    [Fact]
    public void PlainRender_SubstitutesValuesLiterally()
    {
        TemplateVersion template = ValidDraft(out _);
        TemplateVariableSchema schema = Schema();

        string rendered = SafeTemplateRenderer.RenderPlain(template, schema, Values());

        Assert.Equal("Hello Ada, order total 12.50 (false) at 2026-12-21T03:15:00Z.", rendered);
    }

    [Fact]
    public void HtmlRender_EscapesValuesAndKeepsApprovedMarkup()
    {
        TemplateVersion template = Draft("<p>Hello {{Name}}</p>", out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        values["Name"] = "<b>Ada & \"friends\"</b>";

        string rendered = SafeTemplateRenderer.RenderHtml(template, schema, values);

        Assert.Contains("<p>Hello ", rendered);
        Assert.Contains("</p>", rendered);
        Assert.DoesNotContain("<b>Ada", rendered);
        Assert.Contains("&lt;b&gt;Ada &amp; &quot;friends&quot;&lt;/b&gt;", rendered);
    }

    [Fact]
    public void HtmlRender_IsDeterministicForSameInputs()
    {
        TemplateVersion template = ValidDraft(out _);
        TemplateVariableSchema schema = Schema();
        Dictionary<string, string> values = Values();

        string first = SafeTemplateRenderer.RenderHtml(template, schema, values);
        string second = SafeTemplateRenderer.RenderHtml(template, schema, Values());

        Assert.Equal(first, second);
        Assert.Equal("Hello Ada, order total 12.50 (false) at 2026-12-21T03:15:00Z.", first);
    }

    [Fact]
    public void HtmlRender_EscapesQuotesSoValuesCannotBreakOutOfMarkup()
    {
        TemplateVersion template = Draft("<a href=\"{{Url}}\">link</a>", out _);
        TemplateVariableSchema schema = TemplateVariableSchema.Create(new[]
        {
            TemplateVariableDefinition.Create("Url", TemplateVariableType.String, true, 2048),
        });
        var values = new Dictionary<string, string> { ["Url"] = "\" onmouseover=\"alert(1)" };

        string rendered = SafeTemplateRenderer.RenderHtml(template, schema, values);

        Assert.Contains("&quot; onmouseover=&quot;alert(1)", rendered);
        Assert.DoesNotContain("href=\"\" onmouseover=", rendered);
    }

    [Fact]
    public void PlaceholderStartingWithDigit_IsAcceptedWhenDeclared()
    {
        TemplateVersion template = Draft("Code: {{1st}}", out _);
        TemplateVariableSchema schema = TemplateVariableSchema.Create(new[]
        {
            TemplateVariableDefinition.Create("1st", TemplateVariableType.String, true, 16),
        });
        var values = new Dictionary<string, string> { ["1st"] = "A1" };

        Assert.Equal("Code: A1", SafeTemplateRenderer.RenderPlain(template, schema, values));
        Assert.Equal("Code: A1", SafeTemplateRenderer.RenderHtml(template, schema, values));
    }

    [Fact]
    public void PlainRender_IsDeterministicForSameInputs()
    {
        TemplateVersion template = ValidDraft(out _);
        TemplateVariableSchema schema = Schema();

        string first = SafeTemplateRenderer.RenderPlain(template, schema, Values());
        string second = SafeTemplateRenderer.RenderPlain(template, schema, new Dictionary<string, string>(Values(), StringComparer.Ordinal));

        Assert.Equal(first, second);
        Assert.Equal(first, SafeTemplateRenderer.RenderPlain(template, schema, Values()));
    }

    [Fact]
    public void MissingRequiredValue_Throws()
    {
        TemplateVersion template = ValidDraft(out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        values.Remove("Total");

        SingleRenderException(() => SafeTemplateRenderer.RenderPlain(template, schema, values));
    }

    [Fact]
    public void MissingOptionalValueThatIsReferenced_Throws()
    {
        TemplateVersion template = Draft("Hello {{Name}} ({{Code}})", out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        values.Remove("Code");

        SingleRenderException(() => SafeTemplateRenderer.RenderHtml(template, schema, values));
    }

    [Fact]
    public void UndeclaredSuppliedKey_Throws()
    {
        TemplateVersion template = ValidDraft(out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        values["Unexpected"] = "x";

        SingleRenderException(() => SafeTemplateRenderer.RenderPlain(template, schema, values));
    }

    [Fact]
    public void UndeclaredPlaceholder_Throws()
    {
        TemplateVersion template = Draft("Hello {{Name}} and {{Unknown}}", out _);
        TemplateVariableSchema schema = Schema();

        SingleRenderException(() => SafeTemplateRenderer.RenderPlain(template, schema, Values()));
    }

    [Fact]
    public void MalformedPlaceholder_Throws()
    {
        TemplateVersion template = Draft("Hello {{Name", out _);
        TemplateVariableSchema schema = Schema();

        SingleRenderException(() => SafeTemplateRenderer.RenderPlain(template, schema, Values()));
    }

    [Fact]
    public void MalformedPlaceholderWithInnerBraces_Throws()
    {
        TemplateVersion template = Draft("Hello {{{{Name}}}}", out _);
        TemplateVariableSchema schema = Schema();

        SingleRenderException(() => SafeTemplateRenderer.RenderPlain(template, schema, Values()));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JavaScript:alert(1)")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("file:///C:/secret.txt")]
    [InlineData("  javascript:alert(1)")]
    public void BlockedUriScheme_Throws(string value)
    {
        TemplateVersion template = Draft("Hello {{Name}}", out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        values["Name"] = value;

        SingleRenderException(() => SafeTemplateRenderer.RenderHtml(template, schema, values));
        SingleRenderException(() => SafeTemplateRenderer.RenderPlain(template, schema, values));
    }

    [Theory]
    [InlineData("java\tscript:alert(1)")]
    [InlineData("java\nscript:alert(1)")]
    [InlineData("java\rscript:alert(1)")]
    [InlineData("java\r\nscript:alert(1)")]
    public void TabOrNewlineSplitBlockedScheme_ThrowsInHrefContext(string value)
    {
        TemplateVersion template = Draft("<a href='{{Url}}'>link</a>", out _);
        TemplateVariableSchema schema = TemplateVariableSchema.Create(new[]
        {
            TemplateVariableDefinition.Create("Url", TemplateVariableType.String, true, 2048),
        });
        var values = new Dictionary<string, string> { ["Url"] = value };

        // The URL Standard strips ASCII tab/LF/CR before parsing, so these are javascript: URLs
        // and must be rejected rather than emitted into the href.
        SingleRenderException(() => SafeTemplateRenderer.RenderHtml(template, schema, values));
        SingleRenderException(() => SafeTemplateRenderer.RenderPlain(template, schema, values));
    }

    [Theory]
    [InlineData("https://example.com/order/1")]
    [InlineData("mailto:ada@example.com")]
    [InlineData("/relative/order/1")]
    [InlineData("order 12:50 arrives")]
    public void AllowlistedOrRelativeValues_AreAccepted(string value)

    {
        TemplateVersion template = Draft("Hello {{Name}} at {{Code}}", out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        values["Code"] = value;

        string rendered = SafeTemplateRenderer.RenderHtml(template, schema, values);

        Assert.Contains(value.Replace("&", "&amp;"), rendered);
    }

    [Fact]
    public void TypedValues_AreValidatedAndPassedThrough()
    {
        TemplateVersion template = ValidDraft(out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        values["Total"] = "007.5";
        values["Active"] = "TRUE";
        values["At"] = "2026-12-21T03:15:00.0000000Z";

        string rendered = SafeTemplateRenderer.RenderPlain(template, schema, values);

        Assert.Contains("007.5", rendered);
        Assert.Contains("TRUE", rendered);
        Assert.Contains("2026-12-21T03:15:00.0000000Z", rendered);
    }

    [Theory]
    [InlineData("Total", "not-a-number")]
    [InlineData("Active", "yes")]
    [InlineData("At", "not-a-date")]
    public void TypeMismatch_Throws(string variable, string value)
    {
        TemplateVersion template = ValidDraft(out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        values[variable] = value;

        SingleRenderException(() => SafeTemplateRenderer.RenderPlain(template, schema, values));
    }

    [Fact]
    public void ValueIsNotReSubstituted()
    {
        TemplateVersion template = Draft("Hello {{Name}}", out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        values["Name"] = "{{Total}}";

        string plain = SafeTemplateRenderer.RenderPlain(template, schema, values);
        string html = SafeTemplateRenderer.RenderHtml(template, schema, values);

        Assert.Equal("Hello {{Total}}", plain);
        Assert.Equal("Hello {{Total}}", html);
    }

    [Fact]
    public void OverlongValue_Throws()
    {
        TemplateVersion template = ValidDraft(out _);
        TemplateVariableSchema schema = Schema();
        var values = Values();
        values["Name"] = new string('x', 65);

        SingleRenderException(() => SafeTemplateRenderer.RenderPlain(template, schema, values));
    }

    [Fact]
    public void TemplateWithoutPlaceholders_ReturnsApprovedContent()
    {
        TemplateVersion template = Draft("<p>No variables</p>", out _);
        TemplateVariableSchema schema = Schema();

        Assert.Equal("<p>No variables</p>", SafeTemplateRenderer.RenderPlain(template, schema, Values()));
        Assert.Equal("<p>No variables</p>", SafeTemplateRenderer.RenderHtml(template, schema, Values()));
    }

    [Fact]
    public void NullArguments_ThrowArgumentNull()
    {
        TemplateVersion template = ValidDraft(out _);
        TemplateVariableSchema schema = Schema();

        Assert.Throws<ArgumentNullException>(
            () => SafeTemplateRenderer.RenderPlain(null!, schema, Values()));
        Assert.Throws<ArgumentNullException>(
            () => SafeTemplateRenderer.RenderHtml(template, null!, Values()));
        Assert.Throws<ArgumentNullException>(
            () => SafeTemplateRenderer.RenderPlain(template, schema, null!));
    }
}