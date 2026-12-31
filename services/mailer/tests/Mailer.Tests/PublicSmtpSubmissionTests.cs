using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Intake;
using Mailer.Domain.Customers;
using Mailer.Domain.Messages;
using Mailer.Domain.Security;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Mailer.Infrastructure;
using Mailer.Ports;
using Mailer.Tests.Fixtures;
using Mailer.Transport.Fake;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0212: verifies the test-only beta-shaped authenticated SMTP submission contract
/// reusing the MLR-0193 <see cref="SmtpSubmissionHandler"/> and durable intake boundary.
/// Uses synthetic credentials, .invalid fixture domains, fake transport, and loopback-only
/// listeners with public bind disabled.
/// </summary>
public sealed class PublicSmtpSubmissionTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 31, 10, 0, 0, TimeSpan.Zero);
    private static readonly Scope PrimaryScope = Scope.Create(
        TenantId.Create("tenant_alpha"),
        AppId.Create("app_core"),
        StreamId.Create("stream_tx"));
    private static readonly Scope OtherStreamScope = Scope.Create(
        TenantId.Create("tenant_alpha"),
        AppId.Create("app_core"),
        StreamId.Create("stream_mkt"));
    private static readonly Scope InactiveProjectScope = Scope.Create(
        TenantId.Create("tenant_gamma"),
        AppId.Create("app_inactive"),
        StreamId.Create("stream_tx"));

    private const string PrimaryApiKey = "mlr_test_public_smtp_key_alpha_01";
    private const string InactiveProjectApiKey = "mlr_test_public_smtp_key_inactive_02";
    private const string ExpiredApiKey = "mlr_test_public_smtp_key_expired_03";
    private const string RevokedApiKey = "mlr_test_public_smtp_key_revoked_04";
    private const string PrimarySenderAddress = "noreply@sender-alpha.invalid";
    private const string OtherStreamSenderAddress = "marketing@sender-alpha.invalid";

    [Fact]
    public async Task PublicBind_IsDisabledByDefault_AndFailsClosedIfEnabled()
    {
        var defaultOptions = new PublicSmtpSubmissionOptions();
        Assert.False(defaultOptions.PublicBindEnabled);

        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        Assert.Throws<InvalidOperationException>(() => CreateHarness(cert, publicBindEnabled: true));

        TestHarness harness = CreateHarness(cert);
        await using var listener = new LoopbackSmtpListener(harness.Handler.InnerHandler);
        Assert.Equal(IPAddress.Loopback, listener.BindAddress);
        Assert.NotEqual(IPAddress.Any, listener.BindAddress);
    }

    [Fact]
    public async Task MissingAuth_InvalidCredentials_AndInactiveProject_FailClosed()
    {
        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        TestHarness harness = CreateHarness(cert);

        await using var listener = new LoopbackSmtpListener(harness.Handler.InnerHandler);
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(listener.BindAddress, listener.Port);
        await using NetworkStream rawStream = tcp.GetStream();

        Assert.StartsWith("220 ", await ReadSingleReplyAsync(rawStream), StringComparison.Ordinal);

        // Pre-TLS commands fail closed.
        Assert.StartsWith("530 5.7.0", await SendAndReadSingleReplyAsync(rawStream, "AUTH PLAIN"), StringComparison.Ordinal);
        Assert.StartsWith("530 5.7.0", await SendAndReadSingleReplyAsync(rawStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);

        // Upgrade via STARTTLS.
        Assert.StartsWith("220 2.0.0", await SendAndReadSingleReplyAsync(rawStream, "STARTTLS"), StringComparison.Ordinal);
        await using var tlsStream = new SslStream(rawStream, leaveInnerStreamOpen: true, (_, _, _, _) => true);
        await tlsStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        });

        await SendAndReadMultiReplyAsync(tlsStream, "EHLO client.invalid");

        // Missing auth on MAIL FROM / RCPT TO / DATA is rejected with 530 5.7.0.
        Assert.StartsWith("530 5.7.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        Assert.StartsWith("530 5.7.0", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<user@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);
        Assert.StartsWith("530 5.7.0", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);

        // Unknown, expired, revoked, and inactive-project credentials fail closed with 535 5.7.8.
        foreach (string badKey in new[] { "unknown-key", ExpiredApiKey, RevokedApiKey, InactiveProjectApiKey })
        {
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0apikey\0{badKey}"));
            string reply = await SendAndReadSingleReplyAsync(tlsStream, $"AUTH PLAIN {encoded}");
            Assert.StartsWith("535 5.7.8", reply, StringComparison.Ordinal);
        }

        Assert.Empty(harness.Store.CommittedCommands);
    }

    [Fact]
    public async Task WrongStream_AndHeaderSpoofing_AreRejected_AndScopeRemainsServerDerived()
    {
        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        TestHarness harness = CreateHarness(cert, requireImplicitTls: true);

        await using var listener = new LoopbackSmtpListener(harness.Handler.InnerHandler);
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(listener.BindAddress, listener.Port);
        await using SslStream tlsStream = await ConnectImplicitTlsAsync(tcp.GetStream());
        await AuthenticatePlainAsync(tlsStream, PrimaryApiKey);

        // Sender belonging to a different stream (stream_mkt) is rejected for stream_tx credential.
        string wrongStreamMailFrom = await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{OtherStreamSenderAddress}>");
        Assert.StartsWith("550 5.7.1", wrongStreamMailFrom, StringComparison.Ordinal);

        // Valid MAIL FROM, but MIME From: spoofs wrong-stream sender -> rejected without persisting.
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        string recipient = $"user@{FakeTransportFixture.AcceptedHost}";
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<{recipient}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);

        string spoofedMime = BuildMimePayload(
            OtherStreamSenderAddress,
            recipient,
            "Spoofed stream sender",
            "<wrong-stream-001@client.invalid>");
        string spoofReply = await SendDataAndReadReplyAsync(tlsStream, spoofedMime);
        Assert.StartsWith("550 5.7.1", spoofReply, StringComparison.Ordinal);
        Assert.Empty(harness.Store.CommittedCommands);

        // Client-supplied X-Mailer-Stream / X-Tenant-Id headers cannot override server-derived Scope.
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<{recipient}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);

        string headerOverrideMime = BuildMimePayload(
            PrimarySenderAddress,
            recipient,
            "Scope immutability check",
            "<scope-001@client.invalid>",
            extraHeaders: "X-Mailer-Stream: stream_mkt\r\nX-Tenant-Id: tenant_gamma\r\n");
        string okReply = await SendDataAndReadReplyAsync(tlsStream, headerOverrideMime);
        Assert.StartsWith("250 2.0.0 Ok: queued as ", okReply, StringComparison.Ordinal);

        Assert.Single(harness.Store.CommittedCommands);
        Assert.Equal(PrimaryScope, harness.Store.CommittedCommands[0].Message.Scope);
        Assert.Equal(OtherStreamScope.Tenant, PrimaryScope.Tenant);
        Assert.NotEqual(OtherStreamScope, harness.Store.CommittedCommands[0].Message.Scope);
    }

    [Fact]
    public async Task RelayAbuse_NullSender_Suppression_AndBareLf_AreRejectedWithoutPersisting()
    {
        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        var suppression = SuppressionRecord.Create(
            PrimaryScope,
            "suppressed@accepted.invalid",
            SuppressionReason.Complaint,
            "smtp.test",
            "mlr-0212-test",
            FixedNow.AddMinutes(-5));
        TestHarness harness = CreateHarness(cert, requireImplicitTls: true, suppressions: new[] { suppression });

        await using var listener = new LoopbackSmtpListener(harness.Handler.InnerHandler);
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(listener.BindAddress, listener.Port);
        await using SslStream tlsStream = await ConnectImplicitTlsAsync(tcp.GetStream());
        await AuthenticatePlainAsync(tlsStream, PrimaryApiKey);

        // Null sender, source-routing, and percent-hack rejected.
        Assert.StartsWith("550 5.7.1", await SendAndReadSingleReplyAsync(tlsStream, "MAIL FROM:<>"), StringComparison.Ordinal);
        Assert.StartsWith("553 5.1.3", await SendAndReadSingleReplyAsync(tlsStream, "MAIL FROM:<@a.invalid,@b.invalid:noreply@sender-alpha.invalid>"), StringComparison.Ordinal);
        Assert.StartsWith("553 5.1.3", await SendAndReadSingleReplyAsync(tlsStream, "MAIL FROM:<user%relay@sender-alpha.invalid>"), StringComparison.Ordinal);

        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);

        // Non-.invalid external relay domain and suppressed recipient rejected.
        Assert.StartsWith("550 5.7.1", await SendAndReadSingleReplyAsync(tlsStream, "RCPT TO:<relay-target@example.com>"), StringComparison.Ordinal);
        Assert.StartsWith("550 5.7.1", await SendAndReadSingleReplyAsync(tlsStream, "RCPT TO:<suppressed@accepted.invalid>"), StringComparison.Ordinal);

        // Bare LF smuggling rejected.
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<ok@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);

        string bareLfMime = $"From: <{PrimarySenderAddress}>\r\nTo: <ok@{FakeTransportFixture.AcceptedHost}>\r\nSubject: Test\r\nDate: Thu, 31 Dec 2026 10:00:00 +0000\r\nMessage-ID: <bare-lf@client.invalid>\n\r\nBody\r\n.\r\n";
        await tlsStream.WriteAsync(Encoding.ASCII.GetBytes(bareLfMime));
        await tlsStream.FlushAsync();
        Assert.StartsWith("550 5.6.0", await ReadSingleReplyAsync(tlsStream), StringComparison.Ordinal);

        Assert.Empty(harness.Store.CommittedCommands);
    }

    [Fact]
    public async Task QuotaExhaustion_AndLimits_RollBackWithout250_AndZeroOrphans()
    {
        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        TestHarness harness = CreateHarness(cert, requireImplicitTls: true, quotaLimitUnits: 1);

        await using var listener = new LoopbackSmtpListener(harness.Handler.InnerHandler);
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(listener.BindAddress, listener.Port);
        await using SslStream tlsStream = await ConnectImplicitTlsAsync(tcp.GetStream());
        await AuthenticatePlainAsync(tlsStream, PrimaryApiKey);

        // Oversized declaration rejected immediately.
        Assert.StartsWith("552 5.3.4", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}> SIZE=300000"), StringComparison.Ordinal);

        // Recipient cap (10 max).
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        for (int i = 0; i < 10; i++)
        {
            Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<u{i}@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);
        }

        Assert.StartsWith("452 4.5.3", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<u10@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);

        // Reset and submit 2 recipients against a 1-unit quota -> 452 4.7.1 + rollback.
        Assert.StartsWith("250 2.0.0", await SendAndReadSingleReplyAsync(tlsStream, "RSET"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<q1@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<q2@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);

        string mime = BuildMimePayload(PrimarySenderAddress, $"q1@{FakeTransportFixture.AcceptedHost}", "Quota exhausted", "<quota-001@client.invalid>");
        string quotaReply = await SendDataAndReadReplyAsync(tlsStream, mime);
        Assert.StartsWith("452 4.7.1", quotaReply, StringComparison.Ordinal);
        Assert.Contains("30s", quotaReply, StringComparison.Ordinal);

        Assert.Empty(harness.Store.CommittedCommands);
        Assert.Equal(0, harness.Transaction.CommitCount);
        Assert.Equal(1, harness.Transaction.RollbackCount);
        Assert.Equal(0, harness.Quota.TotalReservedUnits(PrimaryScope));
    }

    [Fact]
    public async Task DurabilityFailures_ReturnSafe451Without250_AndRollBackTransaction()
    {
        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        TestHarness harness = CreateHarness(cert, requireImplicitTls: true);

        await using var listener = new LoopbackSmtpListener(harness.Handler.InnerHandler);
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(listener.BindAddress, listener.Port);
        await using SslStream tlsStream = await ConnectImplicitTlsAsync(tcp.GetStream());
        await AuthenticatePlainAsync(tlsStream, PrimaryApiKey);

        string recipient = $"u1@{FakeTransportFixture.AcceptedHost}";
        string mime = BuildMimePayload(PrimarySenderAddress, recipient, "Durability check", "<durability-001@client.invalid>");

        // 1. Quota store failure before commit -> 451 4.3.0, no 250, no leaked diagnostics.
        harness.Quota.ThrowOnNextReserve = new InvalidOperationException("SECRET_QUOTA_STORE_ERROR");
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<{recipient}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);

        string quotaErrReply = await SendDataAndReadReplyAsync(tlsStream, mime);
        Assert.StartsWith("451 4.3.0", quotaErrReply, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_QUOTA_STORE_ERROR", quotaErrReply, StringComparison.Ordinal);
        Assert.Empty(harness.Store.CommittedCommands);
        Assert.Equal(0, harness.Transaction.CommitCount);
        Assert.Equal(1, harness.Transaction.RollbackCount);

        // 2. Intake store failure during commit -> 451 4.3.0, no 250, quota rolled back.
        harness.Store.ThrowOnNextSubmit = new InvalidOperationException("SECRET_SQL_DIAGNOSTIC");
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<{recipient}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);

        string storeErrReply = await SendDataAndReadReplyAsync(tlsStream, mime);
        Assert.StartsWith("451 4.3.0", storeErrReply, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_SQL_DIAGNOSTIC", storeErrReply, StringComparison.Ordinal);
        Assert.Empty(harness.Store.CommittedCommands);
        Assert.Equal(0, harness.Transaction.CommitCount);
        Assert.Equal(2, harness.Transaction.RollbackCount);
        Assert.Equal(0, harness.Quota.TotalReservedUnits(PrimaryScope));
    }

    [Fact]
    public async Task DuplicateAndReplaySafety_CommitsOnce_AndRejectsConflictingContent()
    {
        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        TestHarness harness = CreateHarness(cert, requireImplicitTls: true);

        await using var listener = new LoopbackSmtpListener(harness.Handler.InnerHandler);
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(listener.BindAddress, listener.Port);
        await using SslStream tlsStream = await ConnectImplicitTlsAsync(tcp.GetStream());
        await AuthenticatePlainAsync(tlsStream, PrimaryApiKey);

        string recipient = $"u1@{FakeTransportFixture.AcceptedHost}";
        string mime = BuildMimePayload(PrimarySenderAddress, recipient, "Replay safety", "<replay-001@client.invalid>");

        // 1. Initial durable commit returns 250 with queued MessageId.
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<{recipient}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);
        string okReply1 = await SendDataAndReadReplyAsync(tlsStream, mime);
        Assert.StartsWith("250 2.0.0 Ok: queued as ", okReply1, StringComparison.Ordinal);
        Assert.Single(harness.Store.CommittedCommands);
        Assert.Equal(1, harness.Quota.TotalReservedUnits(PrimaryScope));

        // 2. Identical replay returns same 250 MessageId without extra commit or quota charge.
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<{recipient}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);
        string okReply2 = await SendDataAndReadReplyAsync(tlsStream, mime);
        Assert.Equal(okReply1, okReply2);
        Assert.Single(harness.Store.CommittedCommands);
        Assert.Equal(1, harness.Quota.TotalReservedUnits(PrimaryScope));

        // 3. Conflicting payload with same Message-ID is rejected with 550 5.7.1 Idempotency conflict.
        string conflictingMime = BuildMimePayload(PrimarySenderAddress, recipient, "Modified subject", "<replay-001@client.invalid>");
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<{recipient}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);
        string conflictReply = await SendDataAndReadReplyAsync(tlsStream, conflictingMime);
        Assert.StartsWith("550 5.7.1 Idempotency conflict", conflictReply, StringComparison.Ordinal);
        Assert.Single(harness.Store.CommittedCommands);
        Assert.Equal(1, harness.Quota.TotalReservedUnits(PrimaryScope));

        // 4. Downstream dispatch uses FakeEmailTransport with zero network egress.
        var fakeTransport = new FakeEmailTransport();
        SubmissionResult dispatchResult = await fakeTransport.SubmitAsync(
            FakeTransportFixture.CreateRequest(recipient),
            CancellationToken.None);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, dispatchResult.Outcome);
    }

    private static string BuildMimePayload(
        string from,
        string to,
        string subject,
        string messageId,
        string? extraHeaders = null)
    {
        var sb = new StringBuilder();
        sb.Append($"From: <{from}>\r\n");
        sb.Append($"To: <{to}>\r\n");
        sb.Append($"Subject: {subject}\r\n");
        sb.Append("Date: Thu, 31 Dec 2026 10:00:00 +0000\r\n");
        sb.Append($"Message-ID: {messageId}\r\n");
        if (!string.IsNullOrEmpty(extraHeaders))
        {
            sb.Append(extraHeaders);
        }

        sb.Append("\r\n");
        sb.Append("Hello from public beta-shaped SMTP fixture.\r\n");
        return sb.ToString();
    }

    private static async Task<SslStream> ConnectImplicitTlsAsync(NetworkStream rawStream)
    {
        var tlsStream = new SslStream(rawStream, leaveInnerStreamOpen: true, (_, _, _, _) => true);
        await tlsStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        });

        string greeting = await ReadSingleReplyAsync(tlsStream);
        Assert.StartsWith("220 ", greeting, StringComparison.Ordinal);
        await SendAndReadMultiReplyAsync(tlsStream, "EHLO client.invalid");
        return tlsStream;
    }

    private static async Task AuthenticatePlainAsync(Stream stream, string apiKey)
    {
        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0apikey\0{apiKey}"));
        string reply = await SendAndReadSingleReplyAsync(stream, $"AUTH PLAIN {encoded}");
        Assert.StartsWith("235 2.7.0", reply, StringComparison.Ordinal);
    }

    private static async Task<string> SendAndReadSingleReplyAsync(Stream stream, string command)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(command + "\r\n");
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
        return await ReadSingleReplyAsync(stream);
    }

    private static async Task<List<string>> SendAndReadMultiReplyAsync(Stream stream, string command)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(command + "\r\n");
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();

        var lines = new List<string>();
        while (true)
        {
            string line = await ReadSingleReplyAsync(stream);
            lines.Add(line);
            if (line.Length < 4 || line[3] == ' ')
            {
                break;
            }
        }

        return lines;
    }

    private static async Task<string> SendDataAndReadReplyAsync(Stream stream, string mimeBody)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(mimeBody + ".\r\n");
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
        return await ReadSingleReplyAsync(stream);
    }

    private static async Task<string> ReadSingleReplyAsync(Stream stream)
    {
        var buffer = new List<byte>();
        byte[] single = new byte[1];
        while (true)
        {
            int read = await stream.ReadAsync(single.AsMemory(0, 1));
            if (read == 0)
            {
                throw new EndOfStreamException("Unexpected EOF from SMTP server.");
            }

            if (single[0] == (byte)'\n')
            {
                return Encoding.ASCII.GetString(buffer.ToArray()).TrimEnd('\r');
            }

            buffer.Add(single[0]);
        }
    }

    private static X509Certificate2 CreateEphemeralLoopbackCert()
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=localhost",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        sanBuilder.AddDnsName("localhost");
        request.CertificateExtensions.Add(sanBuilder.Build());

        using X509Certificate2 ephemeral = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddHours(1));

        byte[] pfx = ephemeral.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, ReadOnlySpan<char>.Empty);
    }

    private static TestHarness CreateHarness(
        X509Certificate2 cert,
        bool requireImplicitTls = false,
        bool publicBindEnabled = false,
        int quotaLimitUnits = 100,
        IEnumerable<SuppressionRecord>? suppressions = null)
    {
        var credentials = new InMemoryCredentialLookup(
        [
            ApiCredential.Create(Guid.NewGuid(), PrimaryScope, PrimaryApiKey),
            ApiCredential.Create(Guid.NewGuid(), InactiveProjectScope, InactiveProjectApiKey),
            ApiCredential.Create(Guid.NewGuid(), PrimaryScope, ExpiredApiKey, expiresAt: FixedNow.AddMinutes(-1)),
            ApiCredential.Create(Guid.NewGuid(), PrimaryScope, RevokedApiKey, revokedAt: FixedNow.AddMinutes(-1))
        ]);

        var senders = new InMemorySenderAuthorizer(
            new Dictionary<(Scope, string), SenderIdentity>
            {
                [(PrimaryScope, PrimarySenderAddress)] = SenderIdentity.Create(PrimaryScope, SenderVerificationStatus.Verified, "dkim"),
                [(OtherStreamScope, OtherStreamSenderAddress)] = SenderIdentity.Create(OtherStreamScope, SenderVerificationStatus.Verified, "dkim")
            });

        DateTimeOffset createdAt = FixedNow.AddDays(-1);
        Guid ownerRoleId = Guid.NewGuid();
        CustomerProject activeExternalProject = CustomerProject.CreateInviteOnly(
                Guid.NewGuid(),
                PrimaryScope.Tenant,
                PrimaryScope.App,
                "Alpha Project",
                "owner_alpha",
                createdAt)
            .InviteRole(ownerRoleId, "owner_alpha", CustomerProjectRole.Owner, "owner_alpha", createdAt)
            .AcceptRole(ownerRoleId, createdAt)
            .Activate("owner_alpha", createdAt)
            .EnableExternalActivation("MLR-0212-TEST", "owner_alpha", createdAt);

        CustomerProject inactiveProject = CustomerProject.CreateInviteOnly(
            Guid.NewGuid(),
            InactiveProjectScope.Tenant,
            InactiveProjectScope.App,
            "Inactive Project",
            "owner_gamma",
            createdAt);

        var projectAuthorizer = new InMemoryProjectAuthorizer(
            new Dictionary<(TenantId, AppId), CustomerProject>
            {
                [(PrimaryScope.Tenant, PrimaryScope.App)] = activeExternalProject,
                [(InactiveProjectScope.Tenant, InactiveProjectScope.App)] = inactiveProject
            });

        var store = new InMemoryIntakeStore();
        var quota = new InMemoryIntakeQuota(quotaLimitUnits);
        var tx = new InMemoryIntakeTransaction(store, quota);
        var suppressionLookup = suppressions is null ? null : new InMemorySuppressionLookup(suppressions.ToArray());

        var handler = new PublicSmtpSubmissionHandler(
            credentials,
            senders,
            store,
            quota,
            tx,
            suppressionLookup,
            projectAuthorizer,
            new PublicSmtpSubmissionOptions
            {
                ServerCertificate = cert,
                RequireImplicitTls = requireImplicitTls,
                PublicBindEnabled = publicBindEnabled,
                UtcNow = () => FixedNow
            });

        return new TestHarness(handler, store, quota, tx);
    }

    private sealed record TestHarness(
        PublicSmtpSubmissionHandler Handler,
        InMemoryIntakeStore Store,
        InMemoryIntakeQuota Quota,
        InMemoryIntakeTransaction Transaction);

    private sealed class InMemoryProjectAuthorizer(
        IReadOnlyDictionary<(TenantId, AppId), CustomerProject> projects)
        : IPublicSmtpProjectAuthorizer
    {
        public bool IsScopeAuthorized(Scope scope) =>
            projects.TryGetValue((scope.Tenant, scope.App), out CustomerProject? project)
            && project is { IsActive: true, ExternalActivationEnabled: true };
    }

    private sealed class InMemoryCredentialLookup(IReadOnlyList<ApiCredential> credentials) : ISmtpCredentialLookup
    {
        public ApiCredential? FindByPresentedKey(string? presentedKey)
        {
            if (string.IsNullOrEmpty(presentedKey))
            {
                return null;
            }

            string hash = ApiCredential.ComputeKeyHash(presentedKey);
            return credentials.FirstOrDefault(c => string.Equals(c.KeyHash, hash, StringComparison.Ordinal));
        }
    }

    private sealed class InMemorySenderAuthorizer(IReadOnlyDictionary<(Scope, string), SenderIdentity> senders)
        : ISmtpSenderAuthorizer
    {
        public bool TryResolveVerifiedSender(Scope scope, string senderAddress, out SenderIdentity sender) =>
            senders.TryGetValue((scope, senderAddress.ToLowerInvariant()), out sender);
    }

    private sealed class InMemorySuppressionLookup(IReadOnlyCollection<SuppressionRecord> records) : ISmtpSuppressionLookup
    {
        public IReadOnlyCollection<SuppressionRecord> GetSuppressions(Scope scope) => records;
    }

    private sealed class InMemoryIntakeStore : IIntakeStore
    {
        private readonly Dictionary<(Scope, string), IntakeResult> _idempotency = new();
        private readonly List<IntakeCommand> _staged = new();

        public List<IntakeCommand> CommittedCommands { get; } = new();

        public Exception? ThrowOnNextSubmit { get; set; }

        public Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken cancellationToken = default)
        {
            if (ThrowOnNextSubmit is not null)
            {
                Exception ex = ThrowOnNextSubmit;
                ThrowOnNextSubmit = null;
                throw ex;
            }

            var key = (command.Message.Scope, command.IdempotencyKey);
            if (_idempotency.TryGetValue(key, out IntakeResult? existing))
            {
                if (string.Equals(existing.ContentHash, command.Message.ContentHash, StringComparison.Ordinal))
                {
                    return Task.FromResult(existing with { Decision = IntakeDecision.Duplicate });
                }

                return Task.FromResult(new IntakeResult(
                    existing.MessageId,
                    existing.ContentHash,
                    command.Now,
                    IntakeDecision.Conflict));
            }

            _staged.Add(command);
            var created = new IntakeResult(
                command.Message.Id,
                command.Message.ContentHash,
                command.Now,
                IntakeDecision.Accepted);
            return Task.FromResult(created);
        }

        public void CommitStaged()
        {
            foreach (IntakeCommand cmd in _staged)
            {
                CommittedCommands.Add(cmd);
                _idempotency[(cmd.Message.Scope, cmd.IdempotencyKey)] = new IntakeResult(
                    cmd.Message.Id,
                    cmd.Message.ContentHash,
                    cmd.Now,
                    IntakeDecision.Accepted);
            }

            _staged.Clear();
        }

        public void RollbackStaged() => _staged.Clear();
    }

    private sealed class InMemoryIntakeQuota(int maxUnitsPerScope) : IIntakeQuota
    {
        private readonly Dictionary<Scope, int> _committed = new();
        private readonly Dictionary<Scope, int> _staged = new();
        private readonly Dictionary<(Scope, string), int> _committedKeys = new();
        private readonly Dictionary<(Scope, string), int> _stagedKeys = new();

        public Exception? ThrowOnNextReserve { get; set; }

        public Task<QuotaReservationResult> ReserveAsync(
            Scope scope,
            string reservationKey,
            int units,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnNextReserve is not null)
            {
                Exception ex = ThrowOnNextReserve;
                ThrowOnNextReserve = null;
                throw ex;
            }

            if (_committedKeys.TryGetValue((scope, reservationKey), out int existingUnits))
            {
                return Task.FromResult(new QuotaReservationResult(
                    Guid.NewGuid(),
                    reservationKey,
                    existingUnits,
                    TotalReservedUnits(scope),
                    maxUnitsPerScope,
                    QuotaReservationDecision.Duplicate));
            }

            int current = TotalReservedUnits(scope) + (_staged.TryGetValue(scope, out int s) ? s : 0);
            if (current + units > maxUnitsPerScope)
            {
                return Task.FromResult(new QuotaReservationResult(
                    Guid.Empty,
                    reservationKey,
                    0,
                    current,
                    maxUnitsPerScope,
                    QuotaReservationDecision.Denied));
            }

            _staged[scope] = (_staged.TryGetValue(scope, out int existing) ? existing : 0) + units;
            _stagedKeys[(scope, reservationKey)] = units;
            return Task.FromResult(new QuotaReservationResult(
                Guid.NewGuid(),
                reservationKey,
                units,
                current + units,
                maxUnitsPerScope,
                QuotaReservationDecision.Granted));
        }

        public int TotalReservedUnits(Scope scope) => _committed.TryGetValue(scope, out int v) ? v : 0;

        public void CommitStaged()
        {
            foreach ((Scope scope, int units) in _staged)
            {
                _committed[scope] = TotalReservedUnits(scope) + units;
            }

            foreach (((Scope scope, string key), int units) in _stagedKeys)
            {
                _committedKeys[(scope, key)] = units;
            }

            _staged.Clear();
            _stagedKeys.Clear();
        }

        public void RollbackStaged()
        {
            _staged.Clear();
            _stagedKeys.Clear();
        }
    }

    private sealed class InMemoryIntakeTransaction(InMemoryIntakeStore store, InMemoryIntakeQuota quota)
        : IIntakeTransaction
    {
        public int CommitCount { get; private set; }

        public int RollbackCount { get; private set; }

        public async Task<T> ExecuteAsync<T>(
            Func<CancellationToken, Task<T>> action,
            Func<T, bool> shouldCommit,
            CancellationToken cancellationToken = default)
        {
            try
            {
                T result = await action(cancellationToken);
                if (shouldCommit(result))
                {
                    store.CommitStaged();
                    quota.CommitStaged();
                    CommitCount++;
                }
                else
                {
                    store.RollbackStaged();
                    quota.RollbackStaged();
                    RollbackCount++;
                }

                return result;
            }
            catch
            {
                store.RollbackStaged();
                quota.RollbackStaged();
                RollbackCount++;
                throw;
            }
        }
    }
}
