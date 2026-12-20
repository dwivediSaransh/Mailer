using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Application.Intake;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for bounded recipient input validation: malformed and injected addresses
/// (including raw MIME), unsafe local/reserved recipients, the per-stream recipient bound, and
/// the rule that a denial never carries an accepted recipient set.
/// </summary>
public sealed class RecipientValidatorTests
{
    private static RecipientValidationResult Validate(
        IReadOnlyList<string>? recipients,
        RecipientValidationMode mode = RecipientValidationMode.Local,
        int maxRecipients = RecipientValidator.MaxRecipientsPerRequest)
        => RecipientValidator.Validate(recipients, mode, maxRecipients);

    [Fact]
    public void Validate_AcceptsSingleSyntheticRecipientInLocalMode()
    {
        RecipientValidationResult result = Validate(["dev-recipient@example.invalid"]);

        Assert.True(result.IsValid);
        Assert.Equal(RecipientValidationStatus.Valid, result.Status);
        Assert.Equal(new[] { "dev-recipient@example.invalid" }, result.Recipients);
        Assert.Equal(string.Empty, result.Reason);
    }

    [Fact]
    public void Validate_AcceptsMultipleRecipientsWithinBoundInInputOrder()
    {
        string[] recipients = ["first@example.com", "second@example.net", "third@example.org"];

        RecipientValidationResult result = Validate(recipients);

        Assert.True(result.IsValid);
        Assert.Equal(recipients, result.Recipients);
    }

    [Fact]
    public void Validate_TrimsSurroundingWhitespaceAndReturnsTrimmedAddresses()
    {
        RecipientValidationResult result = Validate(["  dev@example.com  ", "\tqa@example.org\t"]);

        Assert.True(result.IsValid);
        Assert.Equal(new[] { "dev@example.com", "qa@example.org" }, result.Recipients);
    }

    [Theory]
    [InlineData("plainaddress")]
    [InlineData("a@@example.com")]
    [InlineData("a@b@example.com")]
    [InlineData("@example.com")]
    [InlineData("a@")]
    [InlineData(".john@example.com")]
    [InlineData("john.@example.com")]
    [InlineData("jo..hn@example.com")]
    [InlineData("john@example..com")]
    [InlineData("john@-example.com")]
    [InlineData("john@example-.com")]
    [InlineData("john@exa_mple.com")]
    [InlineData("john@example.com.")]
    public void Validate_RejectsMalformedAddress(string address)
    {
        RecipientValidationResult result = Validate([address]);

        Assert.False(result.IsValid);
        Assert.Equal(RecipientValidationStatus.InvalidAddress, result.Status);
        Assert.Null(result.Recipients);
    }

    [Theory]
    [InlineData("dev@example.com\r\nBcc: attacker@evil.test")]
    [InlineData("dev@example.com\nBcc: attacker@evil.test")]
    [InlineData("dev@example.com\rBcc: attacker@evil.test")]
    [InlineData("dev@example.com\u0000Bcc: attacker@evil.test")]
    [InlineData("dev@example.com\u001bBcc: attacker@evil.test")]
    [InlineData("dev boy@example.com")]
    [InlineData("dev\tboy@example.com")]
    public void Validate_RejectsHeaderInjectionOrWhitespace(string address)
    {
        RecipientValidationResult result = Validate([address]);

        Assert.False(result.IsValid);
        Assert.Equal(RecipientValidationStatus.HeaderInjection, result.Status);
        Assert.Null(result.Recipients);
    }

    [Fact]
    public void Validate_RejectsRawMimeBlockAsRecipient()
    {
        string rawMime =
            "MIME-Version: 1.0\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            "\r\n" +
            "Bcc: attacker@evil.test\r\n" +
            "Subject: injected\r\n" +
            "body";

        RecipientValidationResult result = Validate([rawMime]);

        Assert.False(result.IsValid);
        Assert.Equal(RecipientValidationStatus.HeaderInjection, result.Status);
        Assert.Null(result.Recipients);
    }

    [Theory]
    [InlineData("\"Doe, John\" <john@example.com>")]
    [InlineData("john@example.com, attacker@evil.test")]
    [InlineData("john@example.com;attacker@evil.test")]
    [InlineData("john@example.com\\,attacker@evil.test")]
    public void Validate_RejectsListOrDisplayNameSyntax(string address)
    {
        RecipientValidationResult result = Validate([address]);

        Assert.False(result.IsValid);
        Assert.Equal(RecipientValidationStatus.InvalidAddress, result.Status);
        Assert.Null(result.Recipients);
    }

    [Fact]
    public void Validate_RejectsEmptyAddressElement()
    {
        RecipientValidationResult result = Validate(["dev@example.com", "   "]);

        Assert.False(result.IsValid);
        Assert.Equal(RecipientValidationStatus.InvalidAddress, result.Status);
        Assert.Null(result.Recipients);
    }

    [Fact]
    public void Validate_RejectsNullAndEmptyRecipientLists()
    {
        Assert.Equal(RecipientValidationStatus.EmptyRecipients, Validate(null).Status);
        Assert.Equal(RecipientValidationStatus.EmptyRecipients, Validate([]).Status);
    }

    [Theory]
    [InlineData("ceo@ceo")]
    [InlineData("user@localhost")]
    [InlineData("user@internals.local")]
    [InlineData("user@gmail.com")]
    [InlineData("user@example.com.evil.test")]
    public void Validate_RejectsUnsafeLocalRecipientInLocalMode(string address)
    {
        RecipientValidationResult result = Validate([address]);

        Assert.False(result.IsValid);
        Assert.Equal(RecipientValidationStatus.UnsafeLocalRecipient, result.Status);
        Assert.Null(result.Recipients);
    }

    [Theory]
    [InlineData("user@example.test")]
    [InlineData("user@example.invalid")]
    [InlineData("user@example")]
    [InlineData("user@mail.internal")]
    public void Validate_RejectsReservedOrLocalDomainInRemoteMode(string address)
    {
        RecipientValidationResult result = Validate([address], RecipientValidationMode.Remote);

        Assert.False(result.IsValid);
        Assert.Equal(RecipientValidationStatus.UnsafeLocalRecipient, result.Status);
        Assert.Null(result.Recipients);
    }

    [Fact]
    public void Validate_RejectsSyntheticFixtureInRemoteMode()
    {
        // Fixture domains are local-only; a remote runtime must not silently deliver to them.
        RecipientValidationResult result = Validate(["dev-recipient@example.invalid"], RecipientValidationMode.Remote);

        Assert.False(result.IsValid);
        Assert.Equal(RecipientValidationStatus.UnsafeLocalRecipient, result.Status);
    }

    [Theory]
    [InlineData("dev-recipient@contoso.com")]
    [InlineData("first.last+tag@mail.example.co.uk")]
    [InlineData("user@sub-domain.example.com")]
    public void Validate_AcceptsPublicDestinationInRemoteMode(string address)
    {
        RecipientValidationResult result = Validate([address], RecipientValidationMode.Remote);

        Assert.True(result.IsValid);
        Assert.Equal(new[] { address }, result.Recipients);
    }

    [Fact]
    public void Validate_AllowsLocalPartAtBoundAndRejectsOneOver()
    {
        string atBound = new string('a', RecipientValidator.MaxLocalPartLength) + "@example.com";
        string overBound = new string('a', RecipientValidator.MaxLocalPartLength + 1) + "@example.com";

        Assert.True(Validate([atBound]).IsValid);
        Assert.Equal(RecipientValidationStatus.InvalidAddress, Validate([overBound]).Status);
    }

    [Fact]
    public void Validate_EnforcesPerStreamRecipientBound()
    {
        string[] atBound = Enumerable.Range(0, RecipientValidator.MaxRecipientsPerRequest)
            .Select(index => $"user{index}@example.com")
            .ToArray();

        RecipientValidationResult atLimit = Validate(atBound);
        Assert.True(atLimit.IsValid);
        Assert.Equal(atBound, atLimit.Recipients);

        RecipientValidationResult overLimit = Validate([.. atBound, "extra@example.com"]);
        Assert.False(overLimit.IsValid);
        Assert.Equal(RecipientValidationStatus.TooManyRecipients, overLimit.Status);
        Assert.Null(overLimit.Recipients);
    }

    [Fact]
    public void Validate_EnforcesCustomStreamBound()
    {
        string[] recipients = ["one@example.com", "two@example.com", "three@example.com"];

        RecipientValidationResult result = Validate(recipients, maxRecipients: 2);

        Assert.False(result.IsValid);
        Assert.Equal(RecipientValidationStatus.TooManyRecipients, result.Status);
        Assert.Null(result.Recipients);
    }

    [Fact]
    public void Validate_RejectsNonPositiveStreamBound()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => Validate(["one@example.com"], maxRecipients: 0));
    }

    [Fact]
    public void Validate_DenialDoesNotCarryEarlierValidRecipients()
    {
        RecipientValidationResult result = Validate(["good@example.com", "bad@@example.com"]);

        Assert.Equal(RecipientValidationStatus.InvalidAddress, result.Status);
        Assert.Null(result.Recipients);
    }
}