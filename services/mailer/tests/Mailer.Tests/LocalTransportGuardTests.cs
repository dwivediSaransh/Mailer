using System;
using Mailer.Infrastructure;
using Xunit;

namespace Mailer.Tests;

public sealed class LocalTransportGuardTests
{
    private static LocalTransportRequest Request(
        RuntimeMode mode = RuntimeMode.Local,
        IReadOnlyList<string>? recipients = null,
        string sender = "news@example.com",
        string smtpHost = "localhost",
        string? sesRegion = null,
        bool sesCredentials = false) => new()
    {
        Mode = mode,
        Recipients = recipients ?? ["alice@example.com"],
        SenderAddress = sender,
        SmtpHost = smtpHost,
        SesRegion = sesRegion,
        SesCredentialsPresent = sesCredentials
    };

    private static LocalTransportGuardException Reject(LocalTransportRequest request)
    {
        var exception = Assert.Throws<LocalTransportGuardException>(() => LocalTransportGuard.ValidateLocal(request));
        Assert.NotEmpty(exception.Reasons);
        Assert.Contains("Local transport validation failed", exception.Message);
        return exception;
    }

    [Fact]
    public void Local_fake_request_with_synthetic_recipients_and_loopback_smtp_is_allowed()
    {
        LocalTransportAuthorization authorization =
            LocalTransportGuard.ValidateLocal(Request(recipients: ["alice@example.com", "bob@example.net"]));

        Assert.Equal(RuntimeMode.Local, authorization.Mode);
        Assert.Equal(2, authorization.RecipientCount);
        Assert.Equal("news@example.com", authorization.SenderAddress);
        Assert.Equal("localhost", authorization.SmtpHost);
        Assert.True(authorization.ValidatedAtUtc <= DateTimeOffset.UtcNow);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("mail.localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("127.1.2.3")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.10")]
    [InlineData("fc00::1")]
    public void Local_fixture_smtp_hosts_are_allowed(string host)
    {
        LocalTransportAuthorization authorization =
            LocalTransportGuard.ValidateLocal(Request(smtpHost: host));

        Assert.Equal(host, authorization.SmtpHost);
    }

    [Theory]
    [InlineData("smtp.gmail.com")]
    [InlineData("smtp.example.com")]
    [InlineData("1.1.1.1")]
    [InlineData("8.8.8.8")]
    [InlineData("203.0.113.10")]
    [InlineData("8.8.4.4")]
    public void Public_smtp_host_is_rejected_before_any_adapter_is_constructed(string host)
    {
        LocalTransportGuardException exception = Reject(Request(smtpHost: host));

        Assert.Contains("nonlocal endpoint", exception.Reasons[0]);
    }

    [Fact]
    public void Local_mode_with_ses_region_is_rejected_as_a_real_ses_client()
    {
        LocalTransportGuardException exception =
            Reject(Request(sesRegion: "us-east-1"));

        Assert.Contains("real SES", string.Join(" ", exception.Reasons));
    }

    [Fact]
    public void Local_mode_with_ses_credentials_only_is_rejected()
    {
        LocalTransportGuardException exception =
            Reject(Request(sesCredentials: true));

        Assert.Contains("SES credentials", string.Join(" ", exception.Reasons));
    }

    [Fact]
    public void Local_mode_with_both_ses_region_and_credentials_reports_both_reasons()
    {
        LocalTransportGuardException exception =
            Reject(Request(sesRegion: "eu-west-1", sesCredentials: true));

        Assert.Equal(2, exception.Reasons.Count);
    }

    [Fact]
    public void Remote_mode_is_not_authorized_by_the_local_guard()
    {
        LocalTransportGuardException exception =
            Reject(Request(mode: RuntimeMode.Remote));

        Assert.Contains("not a local/test runtime", string.Join(" ", exception.Reasons));
    }

    [Theory]
    [InlineData("alice@gmail.com")]
    [InlineData("alice@outlook.com")]
    [InlineData("alice@localhost")]
    [InlineData("alice@example.com.evil.test")]
    public void Non_synthetic_recipient_is_rejected(string recipient)
    {
        LocalTransportGuardException exception =
            Reject(Request(recipients: ["alice@example.com", recipient]));

        Assert.Contains("not a synthetic fixture address", string.Join(" ", exception.Reasons));
    }

    [Theory]
    [InlineData("ceo@gmail.com")]
    [InlineData("ceo@localhost")]
    public void Non_synthetic_sender_is_rejected(string sender)
    {
        LocalTransportGuardException exception = Reject(Request(sender: sender));

        Assert.Contains("SenderAddress", string.Join(" ", exception.Reasons));
    }

    [Fact]
    public void Comma_separated_recipient_list_is_rejected()
    {
        LocalTransportGuardException exception =
            Reject(Request(recipients: ["alice@example.com, bob@example.com"]));

        Assert.Contains("single bare address", string.Join(" ", exception.Reasons));
    }

    [Fact]
    public void Header_injection_in_recipient_is_rejected()
    {
        LocalTransportGuardException exception =
            Reject(Request(recipients: ["alice@example.com\r\nBcc: victim@example.com"]));

        Assert.Contains("whitespace or control characters", string.Join(" ", exception.Reasons));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_recipient_or_sender_is_rejected(string value)
    {
        LocalTransportGuardException recipientException =
            Reject(Request(recipients: [value]));

        Assert.Contains("is required", string.Join(" ", recipientException.Reasons));

        LocalTransportGuardException senderException = Reject(Request(sender: value));
        Assert.Contains("SenderAddress is required", string.Join(" ", senderException.Reasons));
    }

    [Fact]
    public void Empty_recipient_list_is_rejected()
    {
        LocalTransportGuardException exception = Reject(Request(recipients: []));

        Assert.Contains("At least one synthetic recipient", string.Join(" ", exception.Reasons));
    }

    [Fact]
    public void Null_recipient_list_fails_closed_instead_of_being_treated_as_safe()
    {
        LocalTransportRequest request = new()
        {
            Mode = RuntimeMode.Local,
            Recipients = null!,
            SenderAddress = "news@example.com",
            SmtpHost = "localhost"
        };

        LocalTransportGuardException exception = Reject(request);

        Assert.Contains("Recipients must not be null", string.Join(" ", exception.Reasons));
    }

    [Fact]
    public void Multiple_violations_are_reported_together_and_nothing_is_authorized()
    {
        LocalTransportRequest request = Request(
            recipients: ["alice@gmail.com"],
            sender: "ceo@gmail.com",
            smtpHost: "smtp.gmail.com",
            sesRegion: "us-east-1");

        LocalTransportGuardException exception = Reject(request);

        Assert.Equal(4, exception.Reasons.Count);
        Assert.DoesNotContain(exception.Reasons, reason => reason.Length == 0);
    }

    [Fact]
    public void CollectLocalViolations_returns_empty_for_valid_and_populated_for_invalid_without_throwing()
    {
        Assert.Empty(LocalTransportGuard.CollectLocalViolations(Request()));

        Assert.NotEmpty(LocalTransportGuard.CollectLocalViolations(Request(sesCredentials: true)));
    }

    [Fact]
    public void Null_request_throws_instead_of_returning_an_authorization()
    {
        Assert.Throws<ArgumentNullException>(() => LocalTransportGuard.ValidateLocal(null!));
        Assert.Throws<ArgumentNullException>(() => LocalTransportGuard.CollectLocalViolations(null!));
    }
}