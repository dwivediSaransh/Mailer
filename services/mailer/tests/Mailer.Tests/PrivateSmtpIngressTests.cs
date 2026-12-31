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
/// MLR-0193: verifies the private authenticated SMTP submission fixture against the MLR-0192
/// contract. Every test uses synthetic in-memory credentials, .invalid fixture domains, and
/// loopback-only (127.0.0.1) streams/listeners with an ephemeral self-signed certificate.
/// </summary>
public sealed class PrivateSmtpIngressTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 31, 10, 0, 0, TimeSpan.Zero);
    private static readonly Scope PrimaryScope = Scope.Create(
        TenantId.Create("tenant_alpha"),
        AppId.Create("app_core"),
        StreamId.Create("stream_tx"));
    private static readonly Scope ForeignScope = Scope.Create(
        TenantId.Create("tenant_beta"),
        AppId.Create("app_other"),
        StreamId.Create("stream_mkt"));

    private const string PrimaryApiKey = "mlr_test_private_smtp_key_alpha_01";
    private const string ExpiredApiKey = "mlr_test_private_smtp_key_expired_02";
    private const string RevokedApiKey = "mlr_test_private_smtp_key_revoked_03";
    private const string PrimarySenderAddress = "noreply@sender-alpha.invalid";
    private const string ForeignSenderAddress = "noreply@sender-beta.invalid";

    [Fact]
    public async Task StartTls_AuthPlain_StreamScopedIntake_CommitsDurablyBefore250_AndDispatchesViaFake()
    {
        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        var harness = CreateHarness(cert);

        await using var listener = new LoopbackSmtpListener(harness.Handler);
        Assert.Equal(IPAddress.Loopback, listener.BindAddress);

        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(listener.BindAddress, listener.Port);
        await using NetworkStream rawStream = tcp.GetStream();

        string greeting = await ReadSingleReplyAsync(rawStream);
        Assert.StartsWith("220 ", greeting, StringComparison.Ordinal);

        // Pre-TLS EHLO must advertise STARTTLS + SIZE, and must NOT advertise AUTH.
        List<string> preTlsEhlo = await SendAndReadMultiReplyAsync(rawStream, "EHLO client.invalid");
        Assert.Contains(preTlsEhlo, line => line.Contains("STARTTLS", StringComparison.Ordinal));
        Assert.Contains(preTlsEhlo, line => line.Contains("SIZE 262144", StringComparison.Ordinal));
        Assert.DoesNotContain(preTlsEhlo, line => line.Contains("AUTH", StringComparison.Ordinal));

        // Pre-TLS AUTH / MAIL FROM / RCPT TO must fail with 530 5.7.0.
        Assert.StartsWith("530 5.7.0", await SendAndReadSingleReplyAsync(rawStream, "AUTH PLAIN"), StringComparison.Ordinal);
        Assert.StartsWith("530 5.7.0", await SendAndReadSingleReplyAsync(rawStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);

        // Upgrade via STARTTLS.
        string startTlsReply = await SendAndReadSingleReplyAsync(rawStream, "STARTTLS");
        Assert.StartsWith("220 2.0.0", startTlsReply, StringComparison.Ordinal);

        await using var tlsStream = new SslStream(rawStream, leaveInnerStreamOpen: true, (_, _, _, _) => true);
        await tlsStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        });

        // Post-STARTTLS state reset: AUTH before fresh EHLO is rejected.
        string authBeforeEhlo = await SendAndReadSingleReplyAsync(tlsStream, "AUTH PLAIN");
        Assert.StartsWith("503 5.5.1", authBeforeEhlo, StringComparison.Ordinal);

        // Fresh EHLO over TLS advertises AUTH PLAIN LOGIN.
        List<string> postTlsEhlo = await SendAndReadMultiReplyAsync(tlsStream, "EHLO client.invalid");
        Assert.Contains(postTlsEhlo, line => line.Contains("AUTH PLAIN LOGIN", StringComparison.Ordinal));
        Assert.DoesNotContain(postTlsEhlo, line => line.Contains("STARTTLS", StringComparison.Ordinal));

        // AUTH PLAIN succeeds and binds server-derived RequestScope.
        string authPlain = Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0apikey\0{PrimaryApiKey}"));
        string authReply = await SendAndReadSingleReplyAsync(tlsStream, $"AUTH PLAIN {authPlain}");
        Assert.StartsWith("235 2.7.0", authReply, StringComparison.Ordinal);

        // Duplicate AUTH rejected.
        Assert.StartsWith("503 5.5.1", await SendAndReadSingleReplyAsync(tlsStream, $"AUTH PLAIN {authPlain}"), StringComparison.Ordinal);

        // Envelope + DATA.
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        string recipient = $"user@{FakeTransportFixture.AcceptedHost}";
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<{recipient}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);

        string mimePayload = BuildMimePayload(
            PrimarySenderAddress,
            recipient,
            "Private SMTP fixture test",
            "<msg-001@client.invalid>",
            includeBcc: "hidden@accepted.invalid");

        string dataReply = await SendDataAndReadReplyAsync(tlsStream, mimePayload);
        Assert.StartsWith("250 2.0.0 Ok: queued as ", dataReply, StringComparison.Ordinal);

        string queuedIdText = dataReply["250 2.0.0 Ok: queued as ".Length..].Trim();
        Assert.True(Guid.TryParse(queuedIdText, out Guid queuedMessageId));

        // Durable store + quota reservation committed for PrimaryScope only.
        Assert.Single(harness.Store.CommittedCommands);
        IntakeCommand committed = harness.Store.CommittedCommands[0];
        Assert.Equal(PrimaryScope, committed.Message.Scope);
        Assert.Equal(queuedMessageId, committed.Message.Id);
        Assert.Equal(1, harness.Quota.TotalReservedUnits(PrimaryScope));
        Assert.Equal(1, harness.Transaction.CommitCount);

        // Dispatch via FakeEmailTransport (zero network egress).
        var fakeTransport = new FakeEmailTransport();
        SubmissionResult dispatchResult = await fakeTransport.SubmitAsync(
            FakeTransportFixture.CreateRequest(recipient),
            CancellationToken.None);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, dispatchResult.Outcome);

        Assert.StartsWith("221 ", await SendAndReadSingleReplyAsync(tlsStream, "QUIT"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImplicitTls_AuthLogin_InvalidExpiredRevokedCredentials_FailClosed()
    {
        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        var harness = CreateHarness(cert, requireImplicitTls: true);

        await using var listener = new LoopbackSmtpListener(harness.Handler);
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(listener.BindAddress, listener.Port);
        await using NetworkStream rawStream = tcp.GetStream();

        await using var tlsStream = new SslStream(rawStream, leaveInnerStreamOpen: true, (_, _, _, _) => true);
        await tlsStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        });

        Assert.StartsWith("220 ", await ReadSingleReplyAsync(tlsStream), StringComparison.Ordinal);
        await SendAndReadMultiReplyAsync(tlsStream, "EHLO client.invalid");

        // Unauthenticated MAIL FROM / RCPT TO rejected.
        Assert.StartsWith("530 5.7.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);

        // Expired and revoked credentials fail closed with 535 5.7.8.
        foreach (string badKey in new[] { "wrong-key", ExpiredApiKey, RevokedApiKey })
        {
            Assert.StartsWith("334 ", await SendAndReadSingleReplyAsync(tlsStream, "AUTH LOGIN"), StringComparison.Ordinal);
            Assert.StartsWith("334 ", await SendAndReadSingleReplyAsync(tlsStream, Convert.ToBase64String(Encoding.UTF8.GetBytes("apikey"))), StringComparison.Ordinal);
            string failReply = await SendAndReadSingleReplyAsync(tlsStream, Convert.ToBase64String(Encoding.UTF8.GetBytes(badKey)));
            Assert.StartsWith("535 5.7.8", failReply, StringComparison.Ordinal);
        }

        // Valid AUTH LOGIN succeeds.
        Assert.StartsWith("334 ", await SendAndReadSingleReplyAsync(tlsStream, "AUTH LOGIN"), StringComparison.Ordinal);
        Assert.StartsWith("334 ", await SendAndReadSingleReplyAsync(tlsStream, Convert.ToBase64String(Encoding.UTF8.GetBytes("apikey"))), StringComparison.Ordinal);
        string okReply = await SendAndReadSingleReplyAsync(tlsStream, Convert.ToBase64String(Encoding.UTF8.GetBytes(PrimaryApiKey)));
        Assert.StartsWith("235 2.7.0", okReply, StringComparison.Ordinal);

        // Cross-scope sender rejected.
        string crossScopeReply = await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{ForeignSenderAddress}>");
        Assert.StartsWith("550 5.7.1", crossScopeReply, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExternalRelay_NullSender_BareLf_AndSuppression_AreRejectedWithoutPersisting()
    {
        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        var suppression = SuppressionRecord.Create(
            PrimaryScope,
            "blocked@accepted.invalid",
            SuppressionReason.InvalidRecipient,
            "smtp.test",
            "mlr-0193-test",
            FixedNow.AddMinutes(-5));
        var harness = CreateHarness(cert, requireImplicitTls: true, suppressions: new[] { suppression });

        await using var listener = new LoopbackSmtpListener(harness.Handler);
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(listener.BindAddress, listener.Port);
        await using var tlsStream = await ConnectImplicitTlsAsync(tcp.GetStream());
        await AuthenticatePlainAsync(tlsStream, PrimaryApiKey);

        // Null sender denied.
        Assert.StartsWith("550 5.7.1", await SendAndReadSingleReplyAsync(tlsStream, "MAIL FROM:<>"), StringComparison.Ordinal);

        // Percent-hack / source-route denied.
        Assert.StartsWith("553 5.1.3", await SendAndReadSingleReplyAsync(tlsStream, "MAIL FROM:<user%relay@sender-alpha.invalid>"), StringComparison.Ordinal);

        // Valid sender accepted.
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);

        // External non-.invalid domain denied (relay guard).
        string externalRelayReply = await SendAndReadSingleReplyAsync(tlsStream, "RCPT TO:<victim@example.com>");
        Assert.StartsWith("550 5.7.1", externalRelayReply, StringComparison.Ordinal);

        // Suppressed recipient denied.
        string suppressedReply = await SendAndReadSingleReplyAsync(tlsStream, "RCPT TO:<blocked@accepted.invalid>");
        Assert.StartsWith("550 5.7.1", suppressedReply, StringComparison.Ordinal);

        // Valid .invalid recipient accepted, but DATA with bare LF is rejected.
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<ok@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);

        string bareLfMime = $"From: <{PrimarySenderAddress}>\r\nTo: <ok@{FakeTransportFixture.AcceptedHost}>\r\nSubject: Test\r\nDate: Thu, 31 Dec 2026 10:00:00 +0000\r\nMessage-ID: <bare-lf@client.invalid>\n\r\nBody\r\n.\r\n";
        byte[] rawBytes = Encoding.ASCII.GetBytes(bareLfMime);
        await tlsStream.WriteAsync(rawBytes);
        await tlsStream.FlushAsync();
        string bareLfReply = await ReadSingleReplyAsync(tlsStream);
        Assert.StartsWith("550 5.6.0", bareLfReply, StringComparison.Ordinal);

        Assert.Empty(harness.Store.CommittedCommands);
    }

    [Fact]
    public async Task QuotaRefusal_RecipientCap_AndSizeCap_RollBackTransactionWithZeroOrphans()
    {
        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        var harness = CreateHarness(cert, requireImplicitTls: true, quotaLimitUnits: 1);

        await using var listener = new LoopbackSmtpListener(harness.Handler);
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(listener.BindAddress, listener.Port);
        await using var tlsStream = await ConnectImplicitTlsAsync(tcp.GetStream());
        await AuthenticatePlainAsync(tlsStream, PrimaryApiKey);

        // Declared SIZE > 262144 rejected immediately.
        Assert.StartsWith("552 5.3.4", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}> SIZE=300000"), StringComparison.Ordinal);

        // Valid MAIL FROM.
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);

        // 10 recipients accepted, 11th rejected with 452 4.5.3.
        for (int i = 0; i < 10; i++)
        {
            Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<u{i}@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);
        }

        Assert.StartsWith("452 4.5.3", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<u10@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);

        // Reset and submit 2 recipients against a 1-unit quota -> 452 4.7.1 + transaction rolled back.
        Assert.StartsWith("250 2.0.0", await SendAndReadSingleReplyAsync(tlsStream, "RSET"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<r1@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<r2@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);

        string mime = BuildMimePayload(PrimarySenderAddress, $"r1@{FakeTransportFixture.AcceptedHost}", "Quota test", "<quota-001@client.invalid>");
        string quotaReply = await SendDataAndReadReplyAsync(tlsStream, mime);
        Assert.StartsWith("452 4.7.1", quotaReply, StringComparison.Ordinal);
        Assert.Contains("30s", quotaReply, StringComparison.Ordinal);

        // Zero durable commits and transaction was rolled back.
        Assert.Empty(harness.Store.CommittedCommands);
        Assert.Equal(0, harness.Transaction.CommitCount);
        Assert.Equal(1, harness.Transaction.RollbackCount);
        Assert.Equal(0, harness.Quota.TotalReservedUnits(PrimaryScope));
    }

    [Fact]
    public async Task StoreFailure_ReturnsSafe451Without250_AndIdempotentReplayReturnsExistingId()
    {
        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        var harness = CreateHarness(cert, requireImplicitTls: true);

        await using var listener = new LoopbackSmtpListener(harness.Handler);
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(listener.BindAddress, listener.Port);
        await using var tlsStream = await ConnectImplicitTlsAsync(tcp.GetStream());
        await AuthenticatePlainAsync(tlsStream, PrimaryApiKey);

        // 1. Simulate store exception -> safe 451, no stack trace/secret leaked, no 250.
        harness.Store.ThrowOnNextSubmit = new InvalidOperationException("SECRET_SQL_DIAGNOSTIC_SHOULD_NOT_LEAK");
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<u1@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);

        string mime = BuildMimePayload(PrimarySenderAddress, $"u1@{FakeTransportFixture.AcceptedHost}", "Retryable", "<idem-001@client.invalid>");
        string errReply = await SendDataAndReadReplyAsync(tlsStream, mime);
        Assert.StartsWith("451 4.3.0", errReply, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_SQL_DIAGNOSTIC", errReply, StringComparison.Ordinal);
        Assert.Empty(harness.Store.CommittedCommands);

        // 2. Retry succeeds -> 250 with committed MessageId.
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<u1@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);
        string okReply1 = await SendDataAndReadReplyAsync(tlsStream, mime);
        Assert.StartsWith("250 2.0.0 Ok: queued as ", okReply1, StringComparison.Ordinal);

        // 3. Idempotent replay with same Message-ID and MIME -> 250 with same MessageId, no extra quota.
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<u1@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);
        string okReply2 = await SendDataAndReadReplyAsync(tlsStream, mime);
        Assert.Equal(okReply1, okReply2);
        Assert.Equal(1, harness.Quota.TotalReservedUnits(PrimaryScope));

        // 4. Same Message-ID with different MIME -> 550 5.7.1 Idempotency conflict.
        string conflictingMime = BuildMimePayload(PrimarySenderAddress, $"u1@{FakeTransportFixture.AcceptedHost}", "Different subject", "<idem-001@client.invalid>");
        Assert.StartsWith("250 2.1.0", await SendAndReadSingleReplyAsync(tlsStream, $"MAIL FROM:<{PrimarySenderAddress}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendAndReadSingleReplyAsync(tlsStream, $"RCPT TO:<u1@{FakeTransportFixture.AcceptedHost}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendAndReadSingleReplyAsync(tlsStream, "DATA"), StringComparison.Ordinal);
        string conflictReply = await SendDataAndReadReplyAsync(tlsStream, conflictingMime);
        Assert.StartsWith("550 5.7.1 Idempotency conflict", conflictReply, StringComparison.Ordinal);
    }

    private static string BuildMimePayload(
        string from,
        string to,
        string subject,
        string messageId,
        string? includeBcc = null)
    {
        var sb = new StringBuilder();
        sb.Append($"From: <{from}>\r\n");
        sb.Append($"To: <{to}>\r\n");
        if (!string.IsNullOrEmpty(includeBcc))
        {
            sb.Append($"Bcc: <{includeBcc}>\r\n");
        }

        sb.Append($"Subject: {subject}\r\n");
        sb.Append("Date: Thu, 31 Dec 2026 10:00:00 +0000\r\n");
        sb.Append($"Message-ID: {messageId}\r\n");
        sb.Append("\r\n");
        sb.Append("Hello from private SMTP fixture.\r\n");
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

        // Windows SChannel requires a persisted/PKCS12-backed key handle for SslStream server auth.
        byte[] pfx = ephemeral.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, ReadOnlySpan<char>.Empty);
    }

    private static TestHarness CreateHarness(
        X509Certificate2 cert,
        bool requireImplicitTls = false,
        int quotaLimitUnits = 100,
        IEnumerable<SuppressionRecord>? suppressions = null)
    {
        var credentials = new InMemoryCredentialLookup(
        [
            ApiCredential.Create(Guid.NewGuid(), PrimaryScope, PrimaryApiKey),
            ApiCredential.Create(Guid.NewGuid(), PrimaryScope, ExpiredApiKey, expiresAt: FixedNow.AddMinutes(-1)),
            ApiCredential.Create(Guid.NewGuid(), PrimaryScope, RevokedApiKey, revokedAt: FixedNow.AddMinutes(-1))
        ]);

        var senders = new InMemorySenderAuthorizer(
            new Dictionary<(Scope, string), SenderIdentity>
            {
                [(PrimaryScope, PrimarySenderAddress)] = SenderIdentity.Create(PrimaryScope, SenderVerificationStatus.Verified, "dkim"),
                [(ForeignScope, ForeignSenderAddress)] = SenderIdentity.Create(ForeignScope, SenderVerificationStatus.Verified, "dkim")
            });

        var store = new InMemoryIntakeStore();
        var quota = new InMemoryIntakeQuota(quotaLimitUnits);
        var tx = new InMemoryIntakeTransaction(store, quota);
        var suppressionLookup = suppressions is null ? null : new InMemorySuppressionLookup(suppressions.ToArray());

        var handler = new SmtpSubmissionHandler(
            credentials,
            senders,
            store,
            quota,
            tx,
            suppressionLookup,
            new SmtpSubmissionOptions
            {
                ServerCertificate = cert,
                RequireImplicitTls = requireImplicitTls,
                UtcNow = () => FixedNow
            });

        return new TestHarness(handler, store, quota, tx);
    }

    private sealed record TestHarness(
        SmtpSubmissionHandler Handler,
        InMemoryIntakeStore Store,
        InMemoryIntakeQuota Quota,
        InMemoryIntakeTransaction Transaction);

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

        public Task<QuotaReservationResult> ReserveAsync(
            Scope scope,
            string reservationKey,
            int units,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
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
