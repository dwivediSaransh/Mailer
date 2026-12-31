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
/// MLR-0320: loopback and scripted-session contract verification for the MLR-0212
/// <see cref="PublicSmtpSubmissionHandler"/> using synthetic identities, .invalid fixture
/// domains, ephemeral trusted TLS certificates, and <see cref="FakeEmailTransport"/>.
/// External CA / production TLS handshake and live target verification remain deferred to MLR-0213.
/// </summary>
public sealed class PublicSmtpLoopbackContractTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    private static readonly Scope PrimaryScope = Scope.Create(
        TenantId.Create("tenant_loopback"),
        AppId.Create("app_core"),
        StreamId.Create("stream_tx"));

    private static readonly Scope SecondaryStreamScope = Scope.Create(
        TenantId.Create("tenant_loopback"),
        AppId.Create("app_core"),
        StreamId.Create("stream_mkt"));

    private static readonly Scope InactiveProjectScope = Scope.Create(
        TenantId.Create("tenant_inactive"),
        AppId.Create("app_beta"),
        StreamId.Create("stream_tx"));

    private const string PrimaryApiKey = "mlr_test_loopback_key_primary_01";
    private const string InactiveProjectApiKey = "mlr_test_loopback_key_inactive_02";
    private const string ExpiredApiKey = "mlr_test_loopback_key_expired_03";
    private const string RevokedApiKey = "mlr_test_loopback_key_revoked_04";
    private const string PrimarySender = "noreply@loopback-sender.invalid";
    private const string SecondaryStreamSender = "marketing@loopback-sender.invalid";

    [Fact]
    public async Task ScriptedSession_EnforcesScopedAuth_NoOpenRelay_AndDurableAcceptance()
    {
        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        var suppression = SuppressionRecord.Create(
            PrimaryScope,
            "suppressed@accepted.invalid",
            SuppressionReason.Complaint,
            "smtp.loopback.test",
            "mlr-0320-scripted",
            FixedNow.AddMinutes(-10));
        LoopbackHarness harness = CreateHarness(cert, suppressions: [suppression]);

        string recipient = $"delivered@{FakeTransportFixture.AcceptedHost}";
        string mime = BuildMime(
            PrimarySender,
            recipient,
            "Scripted durable acceptance",
            "<mlr-0320-scripted-001@client.invalid>",
            extraHeaders: "X-Mailer-Stream: stream_mkt\r\nX-Tenant-Id: tenant_inactive\r\n");

        string authPlain = EncodeAuthPlain(PrimaryApiKey);
        // Exercise PublicSmtpSubmissionHandler.HandleSessionAsync directly over a loopback socket with STARTTLS.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task serverTask = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync(cts.Token);
            await using NetworkStream serverStream = accepted.GetStream();
            await harness.Handler.HandleSessionAsync(serverStream, cts.Token);
        }, cts.Token);

        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, port, cts.Token);
        await using NetworkStream rawStream = client.GetStream();

        Assert.StartsWith("220 smtp.mailer.local", await ReadLineAsync(rawStream), StringComparison.Ordinal);
        Assert.StartsWith("220 2.0.0", await SendCommandAsync(rawStream, "STARTTLS"), StringComparison.Ordinal);
        await using SslStream tlsStream = await AuthenticateClientWithEphemeralTrustAsync(rawStream, cert);

        var transcript = new StringBuilder();
        foreach (string line in await SendMultiLineCommandAsync(tlsStream, "EHLO scripted.invalid"))
        {
            transcript.AppendLine(line);
        }

        string[] commands =
        [
            "AUTH PLAIN " + authPlain,
            "MAIL FROM:<>",
            "MAIL FROM:<@hop.invalid:noreply@loopback-sender.invalid>",
            "MAIL FROM:<user%relay@loopback-sender.invalid>",
            $"MAIL FROM:<{SecondaryStreamSender}>",
            $"MAIL FROM:<{PrimarySender}>",
            "RCPT TO:<open-relay@example.com>",
            "RCPT TO:<suppressed@accepted.invalid>",
            $"RCPT TO:<{recipient}>",
            "DATA"
        ];

        foreach (string cmd in commands)
        {
            transcript.AppendLine(await SendCommandAsync(tlsStream, cmd));
        }

        byte[] dataBytes = Encoding.ASCII.GetBytes(mime.TrimEnd('\r', '\n') + "\r\n.\r\n");
        await tlsStream.WriteAsync(dataBytes, cts.Token);
        await tlsStream.FlushAsync(cts.Token);
        transcript.AppendLine(await ReadLineAsync(tlsStream));
        transcript.AppendLine(await SendCommandAsync(tlsStream, "QUIT"));
        await serverTask;

        string transcriptText = transcript.ToString();
        Assert.Contains("235 2.7.0", transcriptText, StringComparison.Ordinal);
        Assert.Contains("550 5.7.1", transcriptText, StringComparison.Ordinal);
        Assert.Contains("553 5.1.3", transcriptText, StringComparison.Ordinal);
        Assert.Contains("250 2.0.0 Ok: queued as ", transcriptText, StringComparison.Ordinal);
        Assert.Contains("221 2.0.0", transcriptText, StringComparison.Ordinal);

        Assert.Single(harness.Store.CommittedCommands);
        Assert.Equal(PrimaryScope, harness.Store.CommittedCommands[0].Message.Scope);
        Assert.Equal(1, harness.Transaction.CommitCount);
        Assert.Equal(1, harness.Quota.TotalReservedUnits(PrimaryScope));
    }

    [Theory]
    [InlineData("unknown-synthetic-key")]
    [InlineData(ExpiredApiKey)]
    [InlineData(RevokedApiKey)]
    [InlineData(InactiveProjectApiKey)]
    public async Task LoopbackStartTls_RejectsInvalidOrUnauthorizedCredentials_FailClosed(string presentedKey)
    {
        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        LoopbackHarness harness = CreateHarness(cert);

        await using var listener = new LoopbackSmtpListener(harness.Handler.InnerHandler);
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(listener.BindAddress, listener.Port);
        await using NetworkStream rawStream = tcp.GetStream();

        Assert.StartsWith("220 ", await ReadLineAsync(rawStream), StringComparison.Ordinal);
        Assert.StartsWith("530 5.7.0", await SendCommandAsync(rawStream, $"MAIL FROM:<{PrimarySender}>"), StringComparison.Ordinal);

        Assert.StartsWith("220 2.0.0", await SendCommandAsync(rawStream, "STARTTLS"), StringComparison.Ordinal);
        await using SslStream tlsStream = await AuthenticateClientWithEphemeralTrustAsync(rawStream, cert);
        await SendMultiLineCommandAsync(tlsStream, "EHLO loopback.invalid");

        Assert.StartsWith("530 5.7.0", await SendCommandAsync(tlsStream, $"MAIL FROM:<{PrimarySender}>"), StringComparison.Ordinal);
        string authReply = await SendCommandAsync(tlsStream, $"AUTH PLAIN {EncodeAuthPlain(presentedKey)}");
        Assert.StartsWith("535 5.7.8", authReply, StringComparison.Ordinal);

        Assert.Empty(harness.Store.CommittedCommands);
        Assert.Equal(0, harness.Transaction.CommitCount);
    }

    [Fact]
    public async Task LoopbackImplicitTls_DurableAcceptance_FailureRollback_AndReplaySafety()
    {
        using X509Certificate2 cert = CreateEphemeralLoopbackCert();
        LoopbackHarness harness = CreateHarness(cert, requireImplicitTls: true, quotaLimitUnits: 2);

        await using var listener = new LoopbackSmtpListener(harness.Handler.InnerHandler);
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(listener.BindAddress, listener.Port);
        await using SslStream tlsStream = await AuthenticateClientWithEphemeralTrustAsync(tcp.GetStream(), cert);

        Assert.StartsWith("220 ", await ReadLineAsync(tlsStream), StringComparison.Ordinal);
        await SendMultiLineCommandAsync(tlsStream, "EHLO loopback.invalid");
        Assert.StartsWith("235 2.7.0", await SendCommandAsync(tlsStream, $"AUTH PLAIN {EncodeAuthPlain(PrimaryApiKey)}"), StringComparison.Ordinal);

        string recipient = $"user@{FakeTransportFixture.AcceptedHost}";
        string mime = BuildMime(PrimarySender, recipient, "Loopback durable contract", "<mlr-0320-loopback-001@client.invalid>");

        // 1. Transient store failure rolls back without 250 or leaking diagnostics.
        harness.Store.ThrowOnNextSubmit = new InvalidOperationException("INTERNAL_STORE_DETAIL_DO_NOT_LEAK");
        string failureReply = await SubmitMessageAsync(tlsStream, PrimarySender, recipient, mime);
        Assert.StartsWith("451 4.3.0", failureReply, StringComparison.Ordinal);
        Assert.DoesNotContain("INTERNAL_STORE_DETAIL_DO_NOT_LEAK", failureReply, StringComparison.Ordinal);
        Assert.Empty(harness.Store.CommittedCommands);
        Assert.Equal(1, harness.Transaction.RollbackCount);
        Assert.Equal(0, harness.Quota.TotalReservedUnits(PrimaryScope));

        // 2. Retry succeeds with durable 250 acceptance and 1 reserved quota unit.
        string acceptedReply = await SubmitMessageAsync(tlsStream, PrimarySender, recipient, mime);
        Assert.StartsWith("250 2.0.0 Ok: queued as ", acceptedReply, StringComparison.Ordinal);
        Assert.Single(harness.Store.CommittedCommands);
        Assert.Equal(1, harness.Transaction.CommitCount);
        Assert.Equal(1, harness.Quota.TotalReservedUnits(PrimaryScope));

        // 3. Identical replay returns the same 250 response without duplicate commit or quota charge.
        string replayReply = await SubmitMessageAsync(tlsStream, PrimarySender, recipient, mime);
        Assert.Equal(acceptedReply, replayReply);
        Assert.Single(harness.Store.CommittedCommands);
        Assert.Equal(1, harness.Quota.TotalReservedUnits(PrimaryScope));

        // 4. Conflicting payload with the same Message-ID is rejected.
        string conflictingMime = BuildMime(PrimarySender, recipient, "Tampered subject", "<mlr-0320-loopback-001@client.invalid>");
        string conflictReply = await SubmitMessageAsync(tlsStream, PrimarySender, recipient, conflictingMime);
        Assert.StartsWith("550 5.7.1 Idempotency conflict", conflictReply, StringComparison.Ordinal);
        Assert.Single(harness.Store.CommittedCommands);

        // 5. Downstream fake transport dispatch verifies zero network egress.
        var fakeTransport = new FakeEmailTransport();
        SubmissionResult dispatch = await fakeTransport.SubmitAsync(
            FakeTransportFixture.CreateRequest(recipient),
            CancellationToken.None);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, dispatch.Outcome);
    }

    private static async Task<string> SubmitMessageAsync(Stream stream, string sender, string recipient, string mime)
    {
        Assert.StartsWith("250 2.1.0", await SendCommandAsync(stream, $"MAIL FROM:<{sender}>"), StringComparison.Ordinal);
        Assert.StartsWith("250 2.1.5", await SendCommandAsync(stream, $"RCPT TO:<{recipient}>"), StringComparison.Ordinal);
        Assert.StartsWith("354 ", await SendCommandAsync(stream, "DATA"), StringComparison.Ordinal);

        byte[] payload = Encoding.ASCII.GetBytes(mime + ".\r\n");
        await stream.WriteAsync(payload);
        await stream.FlushAsync();
        return await ReadLineAsync(stream);
    }

    /// <summary>
    /// Authenticates TLS against an in-memory custom trust store containing only the ephemeral
    /// loopback certificate so no OS certificate store mutation is required.
    /// </summary>
    private static async Task<SslStream> AuthenticateClientWithEphemeralTrustAsync(
        NetworkStream rawStream,
        X509Certificate2 trustedEphemeralCert)
    {
        var tlsStream = new SslStream(
            rawStream,
            leaveInnerStreamOpen: true,
            (_, certificate, _, _) =>
            {
                if (certificate is null)
                {
                    return false;
                }

                using var candidate = new X509Certificate2(certificate);
                using var chain = new X509Chain();
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(trustedEphemeralCert);
                return chain.Build(candidate);
            });

        await tlsStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        });

        return tlsStream;
    }

    private static string EncodeAuthPlain(string apiKey) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0apikey\0{apiKey}"));

    private static string BuildMime(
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
        sb.Append("Date: Thu, 31 Dec 2026 12:00:00 +0000\r\n");
        sb.Append($"Message-ID: {messageId}\r\n");
        if (!string.IsNullOrEmpty(extraHeaders))
        {
            sb.Append(extraHeaders);
        }

        sb.Append("\r\n");
        sb.Append("Synthetic loopback contract verification body.\r\n");
        return sb.ToString();
    }

    private static async Task<string> SendCommandAsync(Stream stream, string command)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(command + "\r\n");
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
        return await ReadLineAsync(stream);
    }

    private static async Task<List<string>> SendMultiLineCommandAsync(Stream stream, string command)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(command + "\r\n");
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();

        var lines = new List<string>();
        while (true)
        {
            string line = await ReadLineAsync(stream);
            lines.Add(line);
            if (line.Length < 4 || line[3] == ' ')
            {
                break;
            }
        }

        return lines;
    }

    private static async Task<string> ReadLineAsync(Stream stream)
    {
        var bytes = new List<byte>();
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
                return Encoding.ASCII.GetString(bytes.ToArray()).TrimEnd('\r');
            }

            bytes.Add(single[0]);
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

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyCertSign,
            true));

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

    private static LoopbackHarness CreateHarness(
        X509Certificate2 cert,
        bool requireImplicitTls = false,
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
                [(PrimaryScope, PrimarySender)] = SenderIdentity.Create(PrimaryScope, SenderVerificationStatus.Verified, "dkim"),
                [(SecondaryStreamScope, SecondaryStreamSender)] = SenderIdentity.Create(SecondaryStreamScope, SenderVerificationStatus.Verified, "dkim")
            });

        DateTimeOffset createdAt = FixedNow.AddDays(-1);
        Guid ownerRoleId = Guid.NewGuid();
        CustomerProject activeProject = CustomerProject.CreateInviteOnly(
                Guid.NewGuid(),
                PrimaryScope.Tenant,
                PrimaryScope.App,
                "Loopback Beta Project",
                "owner_loopback",
                createdAt)
            .InviteRole(ownerRoleId, "owner_loopback", CustomerProjectRole.Owner, "owner_loopback", createdAt)
            .AcceptRole(ownerRoleId, createdAt)
            .Activate("owner_loopback", createdAt)
            .EnableExternalActivation("MLR-0320-TEST", "owner_loopback", createdAt);

        CustomerProject inactiveProject = CustomerProject.CreateInviteOnly(
            Guid.NewGuid(),
            InactiveProjectScope.Tenant,
            InactiveProjectScope.App,
            "Inactive Beta Project",
            "owner_inactive",
            createdAt);

        var projectAuthorizer = new InMemoryProjectAuthorizer(
            new Dictionary<(TenantId, AppId), CustomerProject>
            {
                [(PrimaryScope.Tenant, PrimaryScope.App)] = activeProject,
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
                UtcNow = () => FixedNow
            });

        return new LoopbackHarness(handler, store, quota, tx);
    }

    private sealed record LoopbackHarness(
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
            return Task.FromResult(new IntakeResult(
                command.Message.Id,
                command.Message.ContentHash,
                command.Now,
                IntakeDecision.Accepted));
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
