using System;
using System.Collections.Generic;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Mailer.Tests.Fixtures;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0315: SMTP handoff semantics contract tests on the MLR-0099 private scripted loopback fixture.
///
/// Recorded unsupported capabilities of <see cref="ScriptedSmtpFixture"/>:
/// 1. No STARTTLS or implicit TLS / X.509 certificate negotiation (plaintext 127.0.0.1 loopback only;
///    tests must not bypass TLS validation or treat this fixture as TLS-verified transport).
/// 2. No SMTP AUTH state machine or credential validation (unscripted AUTH returns 502).
/// 3. No built-in <see cref="SmtpCloseBehavior"/> for closing after the DATA "." terminator without
///    sending a final reply (<see cref="SmtpCloseBehavior.AfterResponse"/> on DATA closes right after 354).
///    Ambiguous post-DATA disconnect is therefore exercised by disposing the fixture after
///    <see cref="ScriptedSmtpFixture.LastData"/> is observed while the client awaits the final reply.
/// </summary>
public sealed partial class SmtpCandidateContractTests
{
    private const string SamplePayload = "Subject: handoff-contract\r\nMessage-ID: <msg-001@example.test>\r\n\r\nhello";

    public enum HandoffOutcome
    {
        AcceptedForHandoff,
        TemporaryReject,
        PermanentReject,
        AmbiguousDisconnect
    }

    [Fact]
    public async Task PreData_MailFrom_5xxPermanentReject_AbortsBeforeData()
    {
        await using ScriptedSmtpFixture fixture = ScriptedSmtpFixture.Create(
            new SmtpScriptedStep("EHLO", ["250 mailer-test.local ESMTP"]),
            new SmtpScriptedStep("MAIL FROM", ["550 5.1.7 Sender address rejected"]),
            new SmtpScriptedStep("QUIT", ["221 2.0.0 Bye"]));

        Assert.Equal(IPAddress.Loopback, fixture.BindAddress);

        await using ScriptedSmtpClient client = await fixture.ConnectAsync();

        IReadOnlyList<string> ehlo = await client.CommandAsync("EHLO relay.example.test");
        Assert.StartsWith("250", ehlo[0], StringComparison.Ordinal);

        IReadOnlyList<string> mailFrom = await client.CommandAsync("MAIL FROM:<blocked@example.test>");
        Assert.Equal(HandoffOutcome.PermanentReject, ClassifySmtpReply(mailFrom[0]));
        Assert.StartsWith("550", mailFrom[0], StringComparison.Ordinal);

        IReadOnlyList<string> quit = await client.CommandAsync("QUIT");
        Assert.StartsWith("221", quit[0], StringComparison.Ordinal);

        Assert.DoesNotContain("DATA", fixture.Commands);
        Assert.Null(fixture.LastData);
    }

    [Fact]
    public async Task PreData_RcptTo_4xxTemporaryReject_AllowsRetryOrResetBeforeData()
    {
        await using ScriptedSmtpFixture fixture = ScriptedSmtpFixture.Create(
            new SmtpScriptedStep("EHLO", ["250 mailer-test.local ESMTP"]),
            new SmtpScriptedStep("MAIL FROM", ["250 2.1.0 OK"]),
            new SmtpScriptedStep("RCPT TO", ["450 4.2.1 Mailbox temporarily unavailable"]),
            new SmtpScriptedStep("RSET", ["250 2.0.0 Reset state"]),
            new SmtpScriptedStep("QUIT", ["221 2.0.0 Bye"]));

        await using ScriptedSmtpClient client = await fixture.ConnectAsync();

        await client.CommandAsync("EHLO relay.example.test");
        await client.CommandAsync("MAIL FROM:<sender@example.test>");

        IReadOnlyList<string> rcpt = await client.CommandAsync("RCPT TO:<deferred@example.test>");
        Assert.Equal(HandoffOutcome.TemporaryReject, ClassifySmtpReply(rcpt[0]));
        Assert.StartsWith("450", rcpt[0], StringComparison.Ordinal);

        IReadOnlyList<string> rset = await client.CommandAsync("RSET");
        Assert.StartsWith("250", rset[0], StringComparison.Ordinal);

        IReadOnlyList<string> quit = await client.CommandAsync("QUIT");
        Assert.StartsWith("221", quit[0], StringComparison.Ordinal);

        Assert.DoesNotContain("DATA", fixture.Commands);
        Assert.Null(fixture.LastData);
    }

    [Fact]
    public async Task PreData_DataCommand4xxOr5xxReject_NeverTransmitsBody()
    {
        await using ScriptedSmtpFixture fixture = ScriptedSmtpFixture.Create(
            new SmtpScriptedStep("EHLO", ["250 mailer-test.local ESMTP"]),
            new SmtpScriptedStep("MAIL FROM", ["250 2.1.0 OK"]),
            new SmtpScriptedStep("RCPT TO", ["250 2.1.5 OK"]),
            new SmtpScriptedStep("DATA", ["554 5.5.1 Error: no valid recipients"]),
            new SmtpScriptedStep("QUIT", ["221 2.0.0 Bye"]));

        await using ScriptedSmtpClient client = await fixture.ConnectAsync();

        await client.CommandAsync("EHLO relay.example.test");
        await client.CommandAsync("MAIL FROM:<sender@example.test>");
        await client.CommandAsync("RCPT TO:<rcpt@example.test>");

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.SendMessageAsync(SamplePayload));
        Assert.Contains("554 5.5.1", ex.Message, StringComparison.Ordinal);

        await client.CommandAsync("QUIT");
        Assert.Null(fixture.LastData);
    }

    [Fact]
    public async Task FinalData_250Acceptance_RecordsHandoffOnly_AndExtractsOptionalQueueId()
    {
        await using ScriptedSmtpFixture fixture = ScriptedSmtpFixture.Create(
            new SmtpScriptedStep("EHLO", ["250 mailer-test.local ESMTP"]),
            new SmtpScriptedStep("MAIL FROM", ["250 2.1.0 OK"]),
            new SmtpScriptedStep("RCPT TO", ["250 2.1.5 OK"]),
            new SmtpScriptedStep("DATA", ["354 End data with <CR><LF>.<CR><LF>", "250 2.0.0 Ok: queued as QID-987654"]),
            new SmtpScriptedStep("QUIT", ["221 2.0.0 Bye"]));

        await using ScriptedSmtpClient client = await fixture.ConnectAsync();

        await client.CommandAsync("EHLO relay.example.test");
        await client.CommandAsync("MAIL FROM:<sender@example.test>");
        await client.CommandAsync("RCPT TO:<rcpt@example.test>");

        IReadOnlyList<string> finalReply = await client.SendMessageAsync(SamplePayload);
        await client.CommandAsync("QUIT");

        Assert.Equal(HandoffOutcome.AcceptedForHandoff, ClassifySmtpReply(finalReply[0]));
        Assert.Equal("QID-987654", TryExtractQueueId(finalReply[0]));
        Assert.Equal(SamplePayload, fixture.LastData);
    }

    [Fact]
    public async Task FinalData_250AcceptanceWithoutQueueId_ReturnsNullQueueId()
    {
        await using ScriptedSmtpFixture fixture = ScriptedSmtpFixture.Create(
            new SmtpScriptedStep("EHLO", ["250 mailer-test.local ESMTP"]),
            new SmtpScriptedStep("MAIL FROM", ["250 2.1.0 OK"]),
            new SmtpScriptedStep("RCPT TO", ["250 2.1.5 OK"]),
            new SmtpScriptedStep("DATA", ["354 End data with <CR><LF>.<CR><LF>", "250 2.0.0 OK"]),
            new SmtpScriptedStep("QUIT", ["221 2.0.0 Bye"]));

        await using ScriptedSmtpClient client = await fixture.ConnectAsync();

        await client.CommandAsync("EHLO relay.example.test");
        await client.CommandAsync("MAIL FROM:<sender@example.test>");
        await client.CommandAsync("RCPT TO:<rcpt@example.test>");

        IReadOnlyList<string> finalReply = await client.SendMessageAsync(SamplePayload);
        await client.CommandAsync("QUIT");

        Assert.Equal(HandoffOutcome.AcceptedForHandoff, ClassifySmtpReply(finalReply[0]));
        Assert.Null(TryExtractQueueId(finalReply[0]));
        Assert.Equal(SamplePayload, fixture.LastData);
    }

    [Theory]
    [InlineData("451 4.3.0 Temporary queue write failure", HandoffOutcome.TemporaryReject)]
    [InlineData("550 5.7.1 Message rejected by policy", HandoffOutcome.PermanentReject)]
    public async Task FinalData_PostData4xxOr5xx_IsNotTreatedAsAccepted(
        string postDataReply,
        HandoffOutcome expectedOutcome)
    {
        await using ScriptedSmtpFixture fixture = ScriptedSmtpFixture.Create(
            new SmtpScriptedStep("EHLO", ["250 mailer-test.local ESMTP"]),
            new SmtpScriptedStep("MAIL FROM", ["250 2.1.0 OK"]),
            new SmtpScriptedStep("RCPT TO", ["250 2.1.5 OK"]),
            new SmtpScriptedStep("DATA", ["354 End data with <CR><LF>.<CR><LF>", postDataReply]),
            new SmtpScriptedStep("QUIT", ["221 2.0.0 Bye"]));

        await using ScriptedSmtpClient client = await fixture.ConnectAsync();

        await client.CommandAsync("EHLO relay.example.test");
        await client.CommandAsync("MAIL FROM:<sender@example.test>");
        await client.CommandAsync("RCPT TO:<rcpt@example.test>");

        IReadOnlyList<string> finalReply = await client.SendMessageAsync(SamplePayload);
        await client.CommandAsync("QUIT");

        Assert.Equal(expectedOutcome, ClassifySmtpReply(finalReply[0]));
        Assert.Null(TryExtractQueueId(finalReply[0]));
        Assert.Equal(SamplePayload, fixture.LastData);
    }

    [Fact]
    public async Task PostData_DisconnectBeforeFinalReply_IsAmbiguousOutcome()
    {
        // ScriptedSmtpFixture does not have a built-in CloseAfterDataTerminator mode:
        // SmtpCloseBehavior.AfterResponse on DATA closes right after 354 (before the body).
        // Leaving only the 354 line and disposing the fixture once LastData is recorded
        // reproduces a peer drop after "." before any 250/4xx/5xx reply arrives.
        await using ScriptedSmtpFixture fixture = ScriptedSmtpFixture.Create(
            new SmtpScriptedStep("EHLO", ["250 mailer-test.local ESMTP"]),
            new SmtpScriptedStep("MAIL FROM", ["250 2.1.0 OK"]),
            new SmtpScriptedStep("RCPT TO", ["250 2.1.5 OK"]),
            new SmtpScriptedStep("DATA", ["354 End data with <CR><LF>.<CR><LF>"]));

        await using ScriptedSmtpClient client = await fixture.ConnectAsync();

        await client.CommandAsync("EHLO relay.example.test");
        await client.CommandAsync("MAIL FROM:<sender@example.test>");
        await client.CommandAsync("RCPT TO:<rcpt@example.test>");

        Task<IReadOnlyList<string>> sendTask = client.SendMessageAsync(SamplePayload);

        for (int attempt = 0; attempt < 50 && fixture.LastData is null; attempt++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(SamplePayload, fixture.LastData);
        await fixture.DisposeAsync();

        await Assert.ThrowsAsync<ScriptedSmtpDisconnectedException>(() => sendTask);
    }

    [Fact]
    public async Task UnsupportedFixtureCapabilities_StartTlsAndAuth_Return502AndRemainPlaintext()
    {
        await using ScriptedSmtpFixture fixture = ScriptedSmtpFixture.Create(
            new SmtpScriptedStep("EHLO", ["250 mailer-test.local ESMTP"]),
            new SmtpScriptedStep("QUIT", ["221 2.0.0 Bye"]));

        await using ScriptedSmtpClient client = await fixture.ConnectAsync();

        IReadOnlyList<string> ehlo = await client.CommandAsync("EHLO relay.example.test");
        Assert.DoesNotContain(ehlo, line => line.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(ehlo, line => line.Contains("AUTH", StringComparison.OrdinalIgnoreCase));

        IReadOnlyList<string> startTls = await client.CommandAsync("STARTTLS");
        Assert.StartsWith("502", startTls[0], StringComparison.Ordinal);

        IReadOnlyList<string> auth = await client.CommandAsync("AUTH PLAIN");
        Assert.StartsWith("502", auth[0], StringComparison.Ordinal);

        await client.CommandAsync("QUIT");
    }

    private static HandoffOutcome ClassifySmtpReply(string replyLine)
    {
        if (string.IsNullOrWhiteSpace(replyLine) || replyLine.Length < 3)
        {
            return HandoffOutcome.AmbiguousDisconnect;
        }

        return replyLine[0] switch
        {
            '2' => HandoffOutcome.AcceptedForHandoff,
            '4' => HandoffOutcome.TemporaryReject,
            '5' => HandoffOutcome.PermanentReject,
            _ => HandoffOutcome.AmbiguousDisconnect
        };
    }

    private static string? TryExtractQueueId(string replyLine)
    {
        if (ClassifySmtpReply(replyLine) != HandoffOutcome.AcceptedForHandoff)
        {
            return null;
        }

        Match queuedAsMatch = QueuedAsRegex().Match(replyLine);
        return queuedAsMatch.Success ? queuedAsMatch.Groups["id"].Value : null;
    }

    [GeneratedRegex(@"queued as (?<id>[A-Za-z0-9._-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex QueuedAsRegex();
}
