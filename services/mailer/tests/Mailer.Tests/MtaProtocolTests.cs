using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;
using Mailer.Tests.Fixtures;
using Mailer.Tests.Fixtures.ProprietaryMta;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0237: focused verification of the bounded fixture-only SMTP state-machine prototype
/// (<see cref="PrivateSmtpServerSession"/> and <see cref="PrivateSmtpClientSession"/>) over
/// in-memory duplex streams with zero network listeners or runtime wiring.
/// </summary>
public sealed class MtaProtocolTests
{
    private const string FixtureSender = "bounce@mailer-sender.invalid";

    [Fact]
    public async Task HappyPath_TransfersSingleRecipientWithDotStuffing_AndCommits250()
    {
        await using var pair = new InMemoryDuplexStreamPair();
        var server = new PrivateSmtpServerSession(pair.ServerStream);
        var client = new PrivateSmtpClientSession(pair.ClientStream);

        Task serverTask = server.RunAsync();

        byte[] mime = Encoding.UTF8.GetBytes(
            "Message-ID: <msg-0237@mailer.invalid>\r\n" +
            "Subject: Private MTA Prototype\r\n" +
            "\r\n" +
            ".leading-dot-line\r\n" +
            "normal-line\r\n" +
            "..double-dot-line");

        TransportSubmission submission = FakeTransportFixture.CreateRequest("user@accepted.invalid") with
        {
            RenderedMime = mime
        };

        SubmissionResult result = await client.SubmitAsync(submission, FixtureSender);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.TransportReceiptId));
        Assert.Equal("smtp_data_250", result.PhaseEvidence);
        Assert.Equal(SmtpSessionState.Accepted250, client.State);

        await client.QuitAsync();
        await serverTask;

        Assert.Equal(SmtpSessionState.Closed, client.State);
        Assert.Equal(SmtpSessionState.Closed, server.State);
        PrivateSmtpEnvelope captured = Assert.Single(server.AcceptedEnvelopes);
        Assert.Equal(FixtureSender, captured.MailFrom);
        Assert.Equal("user@accepted.invalid", captured.RcptTo);
        string receivedText = Encoding.UTF8.GetString(captured.UnstuffedMime);
        Assert.Contains("Message-ID: <msg-0237@mailer.invalid>", receivedText);
        Assert.Contains("\r\n.leading-dot-line\r\n", receivedText);
        Assert.Contains("\r\n..double-dot-line\r\n", receivedText);
    }

    [Fact]
    public async Task ServerStateMachine_RejectsOutOfOrderCommands_AndEnforcesSingleRecipient()
    {
        await using var pair = new InMemoryDuplexStreamPair();
        var server = new PrivateSmtpServerSession(pair.ServerStream);
        Task serverTask = server.RunAsync();

        using var reader = new StreamReader(pair.ClientStream, Encoding.ASCII, leaveOpen: true);
        using var writer = new StreamWriter(pair.ClientStream, Encoding.ASCII, leaveOpen: true)
        {
            NewLine = "\r\n",
            AutoFlush = true
        };

        Assert.StartsWith("220 ", await reader.ReadLineAsync());

        // Out-of-order before EHLO/HELO
        await writer.WriteLineAsync("MAIL FROM:<sender@mailer-sender.invalid>");
        Assert.StartsWith("503 5.5.1", await reader.ReadLineAsync());

        await writer.WriteLineAsync("RSET");
        Assert.StartsWith("503 5.5.1", await reader.ReadLineAsync());

        await writer.WriteLineAsync("HELO client.invalid");
        Assert.StartsWith("250 ", await reader.ReadLineAsync());

        // RCPT TO / DATA before MAIL FROM
        await writer.WriteLineAsync("RCPT TO:<user@accepted.invalid>");
        Assert.StartsWith("503 5.5.1", await reader.ReadLineAsync());

        await writer.WriteLineAsync("DATA");
        Assert.StartsWith("503 5.5.1", await reader.ReadLineAsync());

        await writer.WriteLineAsync("MAIL FROM:<sender@mailer-sender.invalid>");
        Assert.StartsWith("250 2.1.0", await reader.ReadLineAsync());

        // Duplicate MAIL FROM without RSET
        await writer.WriteLineAsync("MAIL FROM:<other@mailer-sender.invalid>");
        Assert.StartsWith("503 5.5.1", await reader.ReadLineAsync());

        await writer.WriteLineAsync("RCPT TO:<one@accepted.invalid>");
        Assert.StartsWith("250 2.1.5", await reader.ReadLineAsync());

        // Second RCPT TO on single-recipient attempt must fail
        await writer.WriteLineAsync("RCPT TO:<two@accepted.invalid>");
        Assert.StartsWith("452 4.5.3", await reader.ReadLineAsync());

        await writer.WriteLineAsync("QUIT");
        Assert.StartsWith("221 2.0.0", await reader.ReadLineAsync());
        await serverTask;
        Assert.Empty(server.AcceptedEnvelopes);
    }

    [Theory]
    [InlineData("MAIL FROM:<@hop1.invalid,@hop2.invalid:user@accepted.invalid>", "553 5.1.3")]
    [InlineData("MAIL FROM:<user%target@relay.invalid>", "553 5.1.3")]
    [InlineData("MAIL FROM:no-brackets@mailer-sender.invalid", "501 5.5.4")]
    public async Task ServerStateMachine_RejectsMalformedAndRoutedAddresses(string command, string expectedPrefix)
    {
        await using var pair = new InMemoryDuplexStreamPair();
        var server = new PrivateSmtpServerSession(pair.ServerStream);
        Task serverTask = server.RunAsync();

        using var reader = new StreamReader(pair.ClientStream, Encoding.ASCII, leaveOpen: true);
        using var writer = new StreamWriter(pair.ClientStream, Encoding.ASCII, leaveOpen: true)
        {
            NewLine = "\r\n",
            AutoFlush = true
        };

        Assert.StartsWith("220 ", await reader.ReadLineAsync());
        await writer.WriteLineAsync("EHLO client.invalid");
        Assert.StartsWith("250-", await reader.ReadLineAsync());
        Assert.StartsWith("250 SIZE", await reader.ReadLineAsync());

        await writer.WriteLineAsync(command);
        Assert.StartsWith(expectedPrefix, await reader.ReadLineAsync());

        await writer.WriteLineAsync("QUIT");
        Assert.StartsWith("221 2.0.0", await reader.ReadLineAsync());
        await serverTask;
    }

    [Fact]
    public async Task ServerStateMachine_RejectsOversizeCommandLine_AndOversizeDataPayload()
    {
        await using var pair = new InMemoryDuplexStreamPair();
        var server = new PrivateSmtpServerSession(pair.ServerStream);
        Task serverTask = server.RunAsync();

        using var reader = new StreamReader(pair.ClientStream, Encoding.ASCII, leaveOpen: true);
        using var writer = new StreamWriter(pair.ClientStream, Encoding.ASCII, leaveOpen: true)
        {
            NewLine = "\r\n",
            AutoFlush = true
        };

        Assert.StartsWith("220 ", await reader.ReadLineAsync());

        string oversizeCommand = "NOOP " + new string('x', PrivateSmtpLimits.MaxCommandLineBytes + 10);
        await writer.WriteLineAsync(oversizeCommand);
        Assert.StartsWith("500 5.5.2", await reader.ReadLineAsync());

        await writer.WriteLineAsync("EHLO client.invalid");
        _ = await reader.ReadLineAsync();
        _ = await reader.ReadLineAsync();

        // Declared SIZE > 256 KiB rejected at MAIL FROM
        await writer.WriteLineAsync($"MAIL FROM:<{FixtureSender}> SIZE={PrivateSmtpLimits.MaxDataBytes + 1}");
        Assert.StartsWith("552 5.3.4", await reader.ReadLineAsync());

        // Undeclared oversize DATA payload rejected at <CRLF>.<CRLF> with zero durable state
        await writer.WriteLineAsync($"MAIL FROM:<{FixtureSender}>");
        Assert.StartsWith("250 2.1.0", await reader.ReadLineAsync());
        await writer.WriteLineAsync("RCPT TO:<user@accepted.invalid>");
        Assert.StartsWith("250 2.1.5", await reader.ReadLineAsync());
        await writer.WriteLineAsync("DATA");
        Assert.StartsWith("354 ", await reader.ReadLineAsync());

        string chunk = new('a', 1024);
        for (int i = 0; i < (PrivateSmtpLimits.MaxDataBytes / 1024) + 2; i++)
        {
            await writer.WriteLineAsync(chunk);
        }

        await writer.WriteLineAsync(".");
        Assert.StartsWith("552 5.3.4", await reader.ReadLineAsync());
        Assert.Equal(SmtpSessionState.Rejected, server.State);
        Assert.Empty(server.AcceptedEnvelopes);

        await writer.WriteLineAsync("QUIT");
        Assert.StartsWith("221 2.0.0", await reader.ReadLineAsync());
        await serverTask;
    }

    [Fact]
    public async Task ServerStateMachine_RsetClearsEnvelope_AndControlLimitClosesSession()
    {
        await using var pair = new InMemoryDuplexStreamPair();
        var server = new PrivateSmtpServerSession(pair.ServerStream);
        Task serverTask = server.RunAsync();

        using var reader = new StreamReader(pair.ClientStream, Encoding.ASCII, leaveOpen: true);
        using var writer = new StreamWriter(pair.ClientStream, Encoding.ASCII, leaveOpen: true)
        {
            NewLine = "\r\n",
            AutoFlush = true
        };

        Assert.StartsWith("220 ", await reader.ReadLineAsync());
        await writer.WriteLineAsync("HELO client.invalid");
        Assert.StartsWith("250 ", await reader.ReadLineAsync());

        await writer.WriteLineAsync($"MAIL FROM:<{FixtureSender}>");
        Assert.StartsWith("250 2.1.0", await reader.ReadLineAsync());

        await writer.WriteLineAsync("RSET");
        Assert.StartsWith("250 2.0.0", await reader.ReadLineAsync());
        Assert.Equal(SmtpSessionState.Greeted, server.State);

        // RCPT TO after RSET must fail because MAIL FROM was cleared
        await writer.WriteLineAsync("RCPT TO:<user@accepted.invalid>");
        Assert.StartsWith("503 5.5.1", await reader.ReadLineAsync());

        // Exhaust remaining control commands (already used 1 RSET out of 8)
        for (int i = 1; i < PrivateSmtpLimits.MaxControlCommandsPerSession; i++)
        {
            await writer.WriteLineAsync("NOOP");
            Assert.StartsWith("250 2.0.0", await reader.ReadLineAsync());
        }

        await writer.WriteLineAsync("NOOP");
        Assert.StartsWith("421 4.7.0", await reader.ReadLineAsync());
        await serverTask;
        Assert.Equal(SmtpSessionState.Closed, server.State);
    }

    [Fact]
    public async Task ClientSession_FailsClosedOnPolicyGuards_WithoutTouchingStream()
    {
        await using var pair = new InMemoryDuplexStreamPair();
        var client = new PrivateSmtpClientSession(pair.ClientStream);

        TransportSubmission nonInvalid = FakeTransportFixture.CreateRequest("user@example.com");
        SubmissionResult domainResult = await client.SubmitAsync(nonInvalid, FixtureSender);
        Assert.Equal(SubmissionOutcome.PolicyBlocked, domainResult.Outcome);
        Assert.Equal("pre_session_domain_guard", domainResult.PhaseEvidence);

        TransportSubmission expired = FakeTransportFixture.CreateRequest("user@accepted.invalid") with
        {
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        };
        SubmissionResult expiredResult = await client.SubmitAsync(
            expired,
            FixtureSender,
            now: DateTimeOffset.UtcNow.AddMinutes(10));
        Assert.Equal(SubmissionOutcome.PolicyBlocked, expiredResult.Outcome);
        Assert.Equal("pre_session_expiry_check", expiredResult.PhaseEvidence);

        TransportSubmission bareLf = FakeTransportFixture.CreateRequest("user@accepted.invalid") with
        {
            RenderedMime = Encoding.UTF8.GetBytes("Subject: test\n\nbody")
        };
        SubmissionResult bareLfResult = await client.SubmitAsync(bareLf, FixtureSender);
        Assert.Equal(SubmissionOutcome.NotAcceptedPermanent, bareLfResult.Outcome);
        Assert.Equal("pre_session_smuggling_check", bareLfResult.PhaseEvidence);

        TransportSubmission oversize = FakeTransportFixture.CreateRequest("user@accepted.invalid") with
        {
            RenderedMime = new byte[PrivateSmtpLimits.MaxDataBytes + 1]
        };
        SubmissionResult oversizeResult = await client.SubmitAsync(oversize, FixtureSender);
        Assert.Equal(SubmissionOutcome.NotAcceptedPermanent, oversizeResult.Outcome);
        Assert.Equal("pre_session_size_check", oversizeResult.PhaseEvidence);
    }

    [Fact]
    public async Task DisconnectBeforeDot_MapsToNotAcceptedTransient_WhileDisconnectAfterDot_QuarantinesAsUnknown()
    {
        // Case 1: Disconnect before <CRLF>.<CRLF> -> NotAcceptedTransient (safe to retry)
        await using (var preDotPair = new InMemoryDuplexStreamPair())
        {
            var preDotClient = new PrivateSmtpClientSession(preDotPair.ClientStream, TimeSpan.FromSeconds(2));

            Task dropBeforeDot = Task.Run(async () =>
            {
                using var reader = new StreamReader(preDotPair.ServerStream, Encoding.ASCII, leaveOpen: true);
                using var writer = new StreamWriter(preDotPair.ServerStream, Encoding.ASCII, leaveOpen: true)
                {
                    NewLine = "\r\n",
                    AutoFlush = true
                };

                await writer.WriteLineAsync("220 mailer-test.local ESMTP");
                _ = await reader.ReadLineAsync(); // EHLO
                await writer.WriteLineAsync("250 mailer-test.local");
                _ = await reader.ReadLineAsync(); // MAIL FROM
                await writer.WriteLineAsync("250 2.1.0 OK");
                _ = await reader.ReadLineAsync(); // RCPT TO
                await writer.WriteLineAsync("250 2.1.5 OK");
                _ = await reader.ReadLineAsync(); // DATA
                await writer.WriteLineAsync("421 4.4.2 Service shutting down before DATA");
            });

            SubmissionResult preDotResult = await preDotClient.SubmitAsync(
                FakeTransportFixture.CreateRequest("user@throttled.invalid"),
                FixtureSender);
            await dropBeforeDot;

            Assert.Equal(SubmissionOutcome.NotAcceptedTransient, preDotResult.Outcome);
            Assert.Null(preDotResult.TransportReceiptId);
            Assert.False(preDotClient.IsTainted);
        }

        // Case 2: Disconnect after <CRLF>.<CRLF> (CommitPending) -> Unknown quarantine & tainted session
        await using var postDotPair = new InMemoryDuplexStreamPair();
        var server = new PrivateSmtpServerSession(
            postDotPair.ServerStream,
            (_, _) => Task.FromResult(PrivateSmtpCommitDecision.DropAfterDot()));
        var client = new PrivateSmtpClientSession(postDotPair.ClientStream, TimeSpan.FromSeconds(2));

        Task serverTask = server.RunAsync();
        SubmissionResult postDotResult = await client.SubmitAsync(
            FakeTransportFixture.CreateRequest("user@ambiguous.invalid"),
            FixtureSender);
        await serverTask;

        Assert.Equal(SubmissionOutcome.Unknown, postDotResult.Outcome);
        Assert.Null(postDotResult.TransportReceiptId);
        Assert.Equal("smtp_commit_pending_unknown", postDotResult.PhaseEvidence);
        Assert.True(client.IsTainted);
        Assert.Equal(SmtpSessionState.AmbiguousUnknown, client.State);
        Assert.Equal(SmtpSessionState.AmbiguousUnknown, server.State);

        // Tainted session must refuse any reuse
        SubmissionResult reuseResult = await client.SubmitAsync(
            FakeTransportFixture.CreateRequest("user@accepted.invalid"),
            FixtureSender);
        Assert.Equal(SubmissionOutcome.Unknown, reuseResult.Outcome);
        Assert.Equal("tainted_session_guard", reuseResult.PhaseEvidence);
    }

    [Fact]
    public void RuntimeAssemblies_DoNotReferenceTestAssembly()
    {
        string testAssemblyName = typeof(MtaProtocolTests).Assembly.GetName().Name!;
        System.Reflection.Assembly[] runtimeAssemblies =
        [
            typeof(TransportSubmission).Assembly,
            typeof(Mailer.Application.Intake.IntakeLimits).Assembly,
            typeof(Mailer.Api.Endpoints.ApiProblem).Assembly,
            System.Reflection.Assembly.Load("Mailer.Worker"),
            System.Reflection.Assembly.Load("Mailer.Feedback.Worker")
        ];

        foreach (System.Reflection.Assembly assembly in runtimeAssemblies)
        {
            Assert.DoesNotContain(
                assembly.GetReferencedAssemblies(),
                r => string.Equals(r.Name, testAssemblyName, StringComparison.OrdinalIgnoreCase));
        }
    }
}
