using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Mailer.Tests.Fixtures;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0099: focused assertions against the private scripted SMTP fixture. Every case runs a real
/// loopback conversation (127.0.0.1 only) and asserts the scripted replies, the recorded commands,
/// the DATA payload and the close behaviour. No case opens a socket outside loopback and no case
/// touches a production transport adapter.
/// </summary>
public sealed class SmtpFixtureTests
{
    private const string GreetingReply = "220 mailer-test.local ESMTP scripted fixture";

    [Fact]
    public async Task ScriptedServer_HappyPath_Replies250_AndRecordsConversation()
    {
        await using ScriptedSmtpFixture fixture = ScriptedSmtpFixture.Create(
            new SmtpScriptedStep("EHLO", ["250 mailer-test.local ESMTP"]),
            new SmtpScriptedStep("MAIL FROM", ["250 2.1.0 OK"]),
            new SmtpScriptedStep("RCPT TO", ["250 2.1.5 OK"]),
            new SmtpScriptedStep("DATA", ["354 End data with <CR><LF>.<CR><LF>", "250 2.0.0 Accepted"]),
            new SmtpScriptedStep("QUIT", ["221 2.0.0 Bye"]));

        // The fixture must be loopback-only by construction: no public egress path.
        Assert.Equal(IPAddress.Loopback, fixture.BindAddress);

        await using ScriptedSmtpClient client = await fixture.ConnectAsync();

        Assert.Equal(new[] { GreetingReply }, client.Greeting);

        IReadOnlyList<string> greeting = await client.CommandAsync("EHLO client.test");
        AssertReplies(greeting, "250 mailer-test.local ESMTP");

        IReadOnlyList<string> mail = await client.CommandAsync("MAIL FROM:<sender@example.test>");
        AssertReplies(mail, "250 2.1.0 OK");

        IReadOnlyList<string> rcpt = await client.CommandAsync("RCPT TO:<rcpt@example.test>");
        AssertReplies(rcpt, "250 2.1.5 OK");

        IReadOnlyList<string> accepted = await client.SendMessageAsync("Subject: fixture\r\n\r\nbody-12345");
        AssertReplies(accepted, "250 2.0.0 Accepted");

        IReadOnlyList<string> quit = await client.CommandAsync("QUIT");
        AssertReplies(quit, "221 2.0.0 Bye");

        Assert.Contains("EHLO client.test", fixture.Commands);
        Assert.Contains("MAIL FROM:<sender@example.test>", fixture.Commands);
        Assert.Contains("RCPT TO:<rcpt@example.test>", fixture.Commands);
        Assert.Contains("DATA", fixture.Commands);
        Assert.Equal("Subject: fixture\r\n\r\nbody-12345", fixture.LastData);
    }

    [Fact]
    public async Task ScriptedServer_4xxIsSurfaced_AndConnectionRemainsUsable()
    {
        await using ScriptedSmtpFixture fixture = ScriptedSmtpFixture.Create(
            new SmtpScriptedStep("EHLO", ["250 mailer-test.local ESMTP"]),
            new SmtpScriptedStep("RCPT TO", ["451 4.7.1 Try again later"]),
            new SmtpScriptedStep("RCPT TO", ["250 2.1.5 OK"]),
            new SmtpScriptedStep("QUIT", ["221 2.0.0 Bye"]));

        await using ScriptedSmtpClient client = await fixture.ConnectAsync();

        Assert.Equal(new[] { GreetingReply }, client.Greeting);

        IReadOnlyList<string> greeting = await client.CommandAsync("EHLO client.test");
        AssertReplies(greeting, "250 mailer-test.local ESMTP");

        IReadOnlyList<string> rejected = await client.CommandAsync("RCPT TO:<soft@example.test>");
        AssertReplies(rejected, "451 4.7.1 Try again later");
        Assert.StartsWith("451", rejected[0], StringComparison.Ordinal);

        // A 4xx is temporary, so the same connection must still accept a retry and a QUIT.
        IReadOnlyList<string> retry = await client.CommandAsync("RCPT TO:<soft@example.test>");
        AssertReplies(retry, "250 2.1.5 OK");

        IReadOnlyList<string> quit = await client.CommandAsync("QUIT");
        AssertReplies(quit, "221 2.0.0 Bye");
    }

    [Fact]
    public async Task ScriptedServer_5xxThenClose_SurfacesReply_AndReportsDisconnect()
    {
        await using ScriptedSmtpFixture fixture = ScriptedSmtpFixture.Create(
            new SmtpScriptedStep("EHLO", ["250 mailer-test.local ESMTP"]),
            new SmtpScriptedStep("RCPT TO", ["550 5.1.1 No such user"], SmtpCloseBehavior.AfterResponse),
            new SmtpScriptedStep("QUIT", ["221 2.0.0 Bye"]));

        await using ScriptedSmtpClient client = await fixture.ConnectAsync();

        Assert.Equal(new[] { GreetingReply }, client.Greeting);

        IReadOnlyList<string> greeting = await client.CommandAsync("EHLO client.test");
        AssertReplies(greeting, "250 mailer-test.local ESMTP");

        IReadOnlyList<string> rejected = await client.CommandAsync("RCPT TO:<unknown@example.test>");
        AssertReplies(rejected, "550 5.1.1 No such user");

        // Terminal 5xx followed by a scripted close: the peer disappears without a 221 farewell.
        Assert.True(await client.WaitForDisconnectAsync());

        await Assert.ThrowsAsync<ScriptedSmtpDisconnectedException>(
            () => client.CommandAsync("RCPT TO:<again@example.test>"));
        Assert.Contains("RCPT TO:<unknown@example.test>", fixture.Commands);
    }

    [Fact]
    public async Task ScriptedServer_ImmediateClose_SendsNoReply_AndCloses()
    {
        await using ScriptedSmtpFixture fixture = ScriptedSmtpFixture.Create(
            new SmtpScriptedStep("EHLO", ["250 mailer-test.local ESMTP"], SmtpCloseBehavior.Immediate),
            new SmtpScriptedStep("QUIT", ["221 2.0.0 Bye"]));

        await using ScriptedSmtpClient client = await fixture.ConnectAsync();

        await Assert.ThrowsAsync<ScriptedSmtpDisconnectedException>(
            () => client.CommandAsync("EHLO client.test"));
        Assert.Contains("EHLO client.test", fixture.Commands);
        Assert.Null(fixture.LastData);
    }

    [Fact]
    public async Task ScriptedServer_UnscriptedCommand_Replies502_AndKeepsServing()
    {
        await using ScriptedSmtpFixture fixture = ScriptedSmtpFixture.Create(
            new SmtpScriptedStep("EHLO", ["250 mailer-test.local ESMTP"]),
            new SmtpScriptedStep("QUIT", ["221 2.0.0 Bye"]));

        await using ScriptedSmtpClient client = await fixture.ConnectAsync();

        Assert.Equal(new[] { GreetingReply }, client.Greeting);

        IReadOnlyList<string> greeting = await client.CommandAsync("EHLO client.test");
        AssertReplies(greeting, "250 mailer-test.local ESMTP");

        IReadOnlyList<string> unknown = await client.CommandAsync("FRMIZ");
        AssertReplies(unknown, "502 5.5.2 Command not implemented");

        IReadOnlyList<string> quit = await client.CommandAsync("QUIT");
        AssertReplies(quit, "221 2.0.0 Bye");

        Assert.Equal(1, fixture.Commands.Count(command => command.StartsWith("EHLO", StringComparison.Ordinal)));
    }

    private static void AssertReplies(IReadOnlyList<string> actual, params string[] expected)
    {
        Assert.Equal(expected.Length, actual.Count);

        for (int index = 0; index < expected.Length; index++)
        {
            Assert.Equal(expected[index], actual[index]);
        }
    }
}