using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Intake;
using Mailer.Ports;

namespace Mailer.Tests.Fixtures.ProprietaryMta;

/// <summary>
/// Bounded SMTP protocol states for the MLR-0237 fixture-only state-machine prototype.
/// </summary>
public enum SmtpSessionState
{
    Disconnected,
    Connected,
    Greeted,
    MailFrom,
    RcptTo,
    DataBody,
    CommitPending,
    Accepted250,
    Rejected,
    AmbiguousUnknown,
    Closed
}

/// <summary>
/// Immutable envelope and unstuffed MIME payload captured upon reaching <c>&lt;CRLF&gt;.&lt;CRLF&gt;</c>.
/// </summary>
public sealed record PrivateSmtpEnvelope(
    string HeloDomain,
    string MailFrom,
    string RcptTo,
    byte[] UnstuffedMime);

/// <summary>
/// Server-side commit decision returned after durable acceptance or scripted fault injection.
/// </summary>
public sealed record PrivateSmtpCommitDecision(
    int ReplyCode,
    string ReplyText,
    bool DisconnectWithoutReply = false)
{
    public static PrivateSmtpCommitDecision Accept(string receiptId) =>
        new(250, $"2.0.0 Ok: queued as {receiptId}");

    public static PrivateSmtpCommitDecision Reject(int code, string text) =>
        new(code, text);

    public static PrivateSmtpCommitDecision DropAfterDot() =>
        new(0, string.Empty, DisconnectWithoutReply: true);
}

/// <summary>
/// In-memory full-duplex stream pair backed by <see cref="Pipe"/> so the prototype exercises
/// real async stream framing without opening any network listener or socket.
/// </summary>
public sealed class InMemoryDuplexStreamPair : IAsyncDisposable
{
    private readonly Pipe _clientToServer = new();
    private readonly Pipe _serverToClient = new();

    public Stream ClientStream { get; }

    public Stream ServerStream { get; }

    public InMemoryDuplexStreamPair()
    {
        ClientStream = new DuplexPipeStream(_serverToClient.Reader, _clientToServer.Writer);
        ServerStream = new DuplexPipeStream(_clientToServer.Reader, _serverToClient.Writer);
    }

    public async ValueTask DisposeAsync()
    {
        await ClientStream.DisposeAsync().ConfigureAwait(false);
        await ServerStream.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class DuplexPipeStream : Stream
    {
        private readonly PipeReader _reader;
        private readonly PipeWriter _writer;
        private readonly Stream _readStream;
        private readonly Stream _writeStream;
        private int _disposed;

        public DuplexPipeStream(PipeReader reader, PipeWriter writer)
        {
            _reader = reader;
            _writer = writer;
            _readStream = reader.AsStream();
            _writeStream = writer.AsStream();
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _writeStream.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            _writeStream.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) =>
            _readStream.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _readStream.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _readStream.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count) =>
            _writeStream.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _writeStream.WriteAsync(buffer, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _writeStream.WriteAsync(buffer, offset, count, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _writer.Complete();
                _reader.Complete();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await _writer.CompleteAsync().ConfigureAwait(false);
                await _reader.CompleteAsync().ConfigureAwait(false);
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Shared protocol bounds and address/MIME hygiene helpers for the MLR-0237 SMTP state machine.
/// </summary>
public static class PrivateSmtpLimits
{
    public const int MaxRecipientsPerTransaction = 1;
    public const int MaxDataBytes = IntakeLimits.DefaultMaxComposedMessageBytes;
    public const int MaxCommandLineBytes = 512;
    public const int MaxReplyLineBytes = 512;
    public const int MaxMultiLineReplyLines = 32;
    public const int MaxControlCommandsPerSession = 8;

    public static bool IsValidFixtureMailbox(string address, bool requireInvalidTld, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(address) || address.Length > 320)
        {
            return false;
        }

        foreach (char ch in address)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                return false;
            }
        }

        // Reject source-routed paths (@a,@b:user@c) and percent-hack (user%target@relay).
        if (address.Contains(':', StringComparison.Ordinal) ||
            address.Contains(',', StringComparison.Ordinal) ||
            address.Contains('%', StringComparison.Ordinal))
        {
            return false;
        }

        int at = address.IndexOf('@');
        if (at <= 0 || at != address.LastIndexOf('@') || at == address.Length - 1)
        {
            return false;
        }

        string domain = address[(at + 1)..];
        if (domain.StartsWith('.') || domain.EndsWith('.') || domain.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (requireInvalidTld && !domain.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        normalized = address;
        return true;
    }

    public static bool HasBareCrOrLf(ReadOnlySpan<byte> mimeBytes)
    {
        for (int i = 0; i < mimeBytes.Length; i++)
        {
            byte b = mimeBytes[i];
            if (b == (byte)'\r')
            {
                if (i + 1 >= mimeBytes.Length || mimeBytes[i + 1] != (byte)'\n')
                {
                    return true;
                }

                i++;
            }
            else if (b == (byte)'\n')
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Bounded server-side SMTP state machine operating over an in-process <see cref="Stream"/>.
/// Enforces HELO/EHLO -> MAIL FROM -> RCPT TO -> DATA -> CommitPending -> Accepted250/Rejected/Closed.
/// </summary>
public sealed class PrivateSmtpServerSession
{
    private readonly Stream _stream;
    private readonly Func<PrivateSmtpEnvelope, CancellationToken, Task<PrivateSmtpCommitDecision>> _commitHandler;
    private readonly List<PrivateSmtpEnvelope> _acceptedEnvelopes = new();
    private readonly List<string> _observedCommands = new();

    private string? _heloDomain;
    private string? _mailFrom;
    private string? _rcptTo;
    private int _controlCommandCount;
    private int _commitSeq;

    public PrivateSmtpServerSession(
        Stream stream,
        Func<PrivateSmtpEnvelope, CancellationToken, Task<PrivateSmtpCommitDecision>>? commitHandler = null)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _commitHandler = commitHandler ?? DefaultAcceptAsync;
        State = SmtpSessionState.Disconnected;
    }

    public SmtpSessionState State { get; private set; }

    public IReadOnlyList<PrivateSmtpEnvelope> AcceptedEnvelopes => _acceptedEnvelopes;

    public IReadOnlyList<string> ObservedCommands => _observedCommands;

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        await WriteLineAsync("220 mailer-test.local ESMTP private-session", cancellationToken).ConfigureAwait(false);
        State = SmtpSessionState.Connected;

        while (!cancellationToken.IsCancellationRequested &&
               State is not (SmtpSessionState.Closed or SmtpSessionState.Disconnected or SmtpSessionState.AmbiguousUnknown))
        {
            LineReadResult lineResult = await ReadCrlfLineAsync(
                _stream,
                PrivateSmtpLimits.MaxCommandLineBytes,
                cancellationToken).ConfigureAwait(false);

            if (lineResult.IsEof)
            {
                State = State == SmtpSessionState.CommitPending
                    ? SmtpSessionState.AmbiguousUnknown
                    : SmtpSessionState.Disconnected;
                break;
            }

            if (lineResult.TooLong)
            {
                await WriteLineAsync("500 5.5.2 Line too long", cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (lineResult.BareLineEnding)
            {
                await WriteLineAsync("500 5.5.2 Bare CR or LF is not permitted", cancellationToken).ConfigureAwait(false);
                continue;
            }

            string line = lineResult.Line!;
            _observedCommands.Add(line);

            await HandleCommandAsync(line, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleCommandAsync(string line, CancellationToken cancellationToken)
    {
        string verb = ExtractVerb(line);

        switch (verb)
        {
            case "EHLO":
            case "HELO":
                await HandleHeloAsync(line, verb == "EHLO", cancellationToken).ConfigureAwait(false);
                break;

            case "MAIL":
                await HandleMailFromAsync(line, cancellationToken).ConfigureAwait(false);
                break;

            case "RCPT":
                await HandleRcptToAsync(line, cancellationToken).ConfigureAwait(false);
                break;

            case "DATA":
                await HandleDataAsync(line, cancellationToken).ConfigureAwait(false);
                break;

            case "RSET":
                await HandleRsetAsync(cancellationToken).ConfigureAwait(false);
                break;

            case "NOOP":
                await HandleNoopAsync(cancellationToken).ConfigureAwait(false);
                break;

            case "QUIT":
                await WriteLineAsync("221 2.0.0 Bye", cancellationToken).ConfigureAwait(false);
                State = SmtpSessionState.Closed;
                break;

            default:
                await WriteLineAsync("502 5.5.1 Command not implemented", cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleHeloAsync(string line, bool isEhlo, CancellationToken cancellationToken)
    {
        if (State is not (SmtpSessionState.Connected or SmtpSessionState.Greeted or SmtpSessionState.Accepted250 or SmtpSessionState.Rejected))
        {
            await WriteLineAsync("503 5.5.1 Bad sequence of commands", cancellationToken).ConfigureAwait(false);
            return;
        }

        string arg = line.Length > 4 ? line[4..].Trim() : string.Empty;
        if (string.IsNullOrWhiteSpace(arg) || arg.Contains(' ', StringComparison.Ordinal))
        {
            await WriteLineAsync("501 5.5.4 Invalid domain argument", cancellationToken).ConfigureAwait(false);
            return;
        }

        ClearEnvelope();
        _heloDomain = arg;
        State = SmtpSessionState.Greeted;

        if (isEhlo)
        {
            await WriteLineAsync("250-mailer-test.local greets " + arg, cancellationToken).ConfigureAwait(false);
            await WriteLineAsync($"250 SIZE {PrivateSmtpLimits.MaxDataBytes}", cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await WriteLineAsync("250 mailer-test.local greets " + arg, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleMailFromAsync(string line, CancellationToken cancellationToken)
    {
        if (State is not (SmtpSessionState.Greeted or SmtpSessionState.Accepted250))
        {
            await WriteLineAsync("503 5.5.1 Bad sequence of commands", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!TryParseAddressCommand(line, "MAIL FROM:", out string? address, out int? declaredSize))
        {
            await WriteLineAsync("501 5.5.4 Syntax error in MAIL FROM", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (declaredSize.HasValue && declaredSize.Value > PrivateSmtpLimits.MaxDataBytes)
        {
            await WriteLineAsync("552 5.3.4 Message size exceeds fixed maximum message size", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!PrivateSmtpLimits.IsValidFixtureMailbox(address!, requireInvalidTld: false, out string normalized))
        {
            await WriteLineAsync("553 5.1.3 Invalid reverse-path mailbox", cancellationToken).ConfigureAwait(false);
            return;
        }

        ClearEnvelope();
        _mailFrom = normalized;
        State = SmtpSessionState.MailFrom;
        await WriteLineAsync("250 2.1.0 Originator OK", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleRcptToAsync(string line, CancellationToken cancellationToken)
    {
        if (State == SmtpSessionState.RcptTo)
        {
            await WriteLineAsync("452 4.5.3 Too many recipients for single-recipient attempt", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (State != SmtpSessionState.MailFrom)
        {
            await WriteLineAsync("503 5.5.1 Bad sequence of commands", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!TryParseAddressCommand(line, "RCPT TO:", out string? address, out _))
        {
            await WriteLineAsync("501 5.5.4 Syntax error in RCPT TO", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!PrivateSmtpLimits.IsValidFixtureMailbox(address!, requireInvalidTld: true, out string normalized))
        {
            await WriteLineAsync("550 5.1.1 Recipient rejected by local fixture domain guard", cancellationToken).ConfigureAwait(false);
            return;
        }

        _rcptTo = normalized;
        State = SmtpSessionState.RcptTo;
        await WriteLineAsync("250 2.1.5 Recipient OK", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleDataAsync(string line, CancellationToken cancellationToken)
    {
        if (!string.Equals(line.Trim(), "DATA", StringComparison.OrdinalIgnoreCase))
        {
            await WriteLineAsync("501 5.5.4 Unexpected argument to DATA", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (State != SmtpSessionState.RcptTo)
        {
            await WriteLineAsync("503 5.5.1 Bad sequence of commands", cancellationToken).ConfigureAwait(false);
            return;
        }

        State = SmtpSessionState.DataBody;
        await WriteLineAsync("354 End data with <CR><LF>.<CR><LF>", cancellationToken).ConfigureAwait(false);

        using var buffer = new MemoryStream();
        bool oversize = false;
        bool bareLineEnding = false;

        while (!cancellationToken.IsCancellationRequested)
        {
            LineReadResult dataLine = await ReadCrlfLineAsync(
                _stream,
                maxLineBytes: PrivateSmtpLimits.MaxDataBytes + 2,
                cancellationToken).ConfigureAwait(false);

            if (dataLine.IsEof)
            {
                State = SmtpSessionState.Disconnected;
                return;
            }

            if (dataLine.BareLineEnding)
            {
                bareLineEnding = true;
            }

            if (dataLine.TooLong)
            {
                oversize = true;
                continue;
            }

            string text = dataLine.Line!;
            if (text == ".")
            {
                break;
            }

            string unstuffed = text.StartsWith("..", StringComparison.Ordinal) ? text[1..] : text;
            if (!oversize && !bareLineEnding)
            {
                byte[] lineBytes = Encoding.UTF8.GetBytes(unstuffed + "\r\n");
                if (buffer.Length + lineBytes.Length > PrivateSmtpLimits.MaxDataBytes)
                {
                    oversize = true;
                    buffer.SetLength(0);
                }
                else
                {
                    buffer.Write(lineBytes, 0, lineBytes.Length);
                }
            }
        }

        if (bareLineEnding)
        {
            ClearEnvelope();
            State = SmtpSessionState.Rejected;
            await WriteLineAsync("500 5.5.2 Bare CR or LF in DATA", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (oversize)
        {
            ClearEnvelope();
            State = SmtpSessionState.Rejected;
            await WriteLineAsync("552 5.3.4 Message size exceeds fixed maximum message size", cancellationToken).ConfigureAwait(false);
            return;
        }

        State = SmtpSessionState.CommitPending;
        var envelope = new PrivateSmtpEnvelope(_heloDomain!, _mailFrom!, _rcptTo!, buffer.ToArray());

        PrivateSmtpCommitDecision decision = await _commitHandler(envelope, cancellationToken).ConfigureAwait(false);
        if (decision.DisconnectWithoutReply)
        {
            State = SmtpSessionState.AmbiguousUnknown;
            await _stream.DisposeAsync().ConfigureAwait(false);
            return;
        }

        if (decision.ReplyCode is >= 200 and < 300)
        {
            _acceptedEnvelopes.Add(envelope);
            ClearEnvelope();
            State = SmtpSessionState.Accepted250;
            await WriteLineAsync($"{decision.ReplyCode} {decision.ReplyText}", cancellationToken).ConfigureAwait(false);
        }
        else
        {
            ClearEnvelope();
            State = SmtpSessionState.Rejected;
            await WriteLineAsync($"{decision.ReplyCode} {decision.ReplyText}", cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleRsetAsync(CancellationToken cancellationToken)
    {
        if (State is SmtpSessionState.Connected or SmtpSessionState.CommitPending)
        {
            await WriteLineAsync("503 5.5.1 Bad sequence of commands", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (++_controlCommandCount > PrivateSmtpLimits.MaxControlCommandsPerSession)
        {
            await WriteLineAsync("421 4.7.0 Too many control commands, closing", cancellationToken).ConfigureAwait(false);
            State = SmtpSessionState.Closed;
            return;
        }

        ClearEnvelope();
        State = SmtpSessionState.Greeted;
        await WriteLineAsync("250 2.0.0 Reset OK", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleNoopAsync(CancellationToken cancellationToken)
    {
        if (State == SmtpSessionState.CommitPending)
        {
            await WriteLineAsync("503 5.5.1 Bad sequence of commands", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (++_controlCommandCount > PrivateSmtpLimits.MaxControlCommandsPerSession)
        {
            await WriteLineAsync("421 4.7.0 Too many control commands, closing", cancellationToken).ConfigureAwait(false);
            State = SmtpSessionState.Closed;
            return;
        }

        await WriteLineAsync("250 2.0.0 OK", cancellationToken).ConfigureAwait(false);
    }

    private void ClearEnvelope()
    {
        _mailFrom = null;
        _rcptTo = null;
    }

    private Task<PrivateSmtpCommitDecision> DefaultAcceptAsync(PrivateSmtpEnvelope _, CancellationToken __)
    {
        int seq = Interlocked.Increment(ref _commitSeq);
        return Task.FromResult(PrivateSmtpCommitDecision.Accept($"local-mta-rcpt-{seq:D4}"));
    }

    private async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(line + "\r\n");
        await _stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string ExtractVerb(string line)
    {
        int space = line.IndexOf(' ');
        string head = space < 0 ? line : line[..space];
        int colon = head.IndexOf(':');
        if (colon >= 0)
        {
            head = head[..colon];
        }

        return head.ToUpperInvariant();
    }

    private static bool TryParseAddressCommand(string line, string prefix, out string? address, out int? declaredSize)
    {
        address = null;
        declaredSize = null;

        if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rest = line[prefix.Length..].TrimStart();
        if (!rest.StartsWith('<'))
        {
            return false;
        }

        int close = rest.IndexOf('>');
        if (close <= 1)
        {
            return false;
        }

        address = rest[1..close];
        string trailing = rest[(close + 1)..].Trim();
        if (string.IsNullOrEmpty(trailing))
        {
            return true;
        }

        if (trailing.StartsWith("SIZE=", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(trailing[5..], out int sizeValue) &&
            sizeValue >= 0)
        {
            declaredSize = sizeValue;
            return true;
        }

        return false;
    }

    internal static async Task<LineReadResult> ReadCrlfLineAsync(
        Stream stream,
        int maxLineBytes,
        CancellationToken cancellationToken)
    {
        var bytes = new List<byte>(128);
        var single = new byte[1];
        bool tooLong = false;
        bool bareCr = false;

        while (true)
        {
            int read = await stream.ReadAsync(single, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return bytes.Count == 0
                    ? LineReadResult.Eof
                    : new LineReadResult(false, tooLong, true, null);
            }

            byte b = single[0];
            if (b == (byte)'\n')
            {
                if (bareCr)
                {
                    if (tooLong)
                    {
                        return new LineReadResult(false, true, false, null);
                    }

                    string text = Encoding.UTF8.GetString(bytes.ToArray());
                    return new LineReadResult(false, false, false, text);
                }

                return new LineReadResult(false, tooLong, true, null);
            }

            if (bareCr)
            {
                return new LineReadResult(false, tooLong, true, null);
            }

            if (b == (byte)'\r')
            {
                bareCr = true;
                continue;
            }

            if (bytes.Count < maxLineBytes)
            {
                bytes.Add(b);
            }
            else
            {
                tooLong = true;
            }
        }
    }

    internal readonly record struct LineReadResult(
        bool IsEof,
        bool TooLong,
        bool BareLineEnding,
        string? Line)
    {
        public static LineReadResult Eof => new(true, false, false, null);
    }
}

/// <summary>
/// Bounded client-side SMTP session executing a single-recipient <see cref="TransportSubmission"/>
/// over an in-process <see cref="Stream"/> and mapping outcomes deterministically into
/// <see cref="SubmissionResult"/>.
/// </summary>
public sealed class PrivateSmtpClientSession
{
    public const string TransportInstanceId = "private_smtp_fixture_v1";

    private readonly Stream _stream;
    private readonly TimeSpan _phaseTimeout;

    public PrivateSmtpClientSession(Stream stream, TimeSpan? phaseTimeout = null)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _phaseTimeout = phaseTimeout ?? TimeSpan.FromSeconds(5);
    }

    public SmtpSessionState State { get; private set; } = SmtpSessionState.Disconnected;

    public bool IsTainted => State == SmtpSessionState.AmbiguousUnknown;

    public async Task<SubmissionResult> SubmitAsync(
        TransportSubmission submission,
        string envelopeSender,
        DateTimeOffset? now = null,
        CancellationToken cancellationToken = default)
    {
        TransportSubmission.Invariants.Validate(submission);

        DateTimeOffset utcNow = now ?? DateTimeOffset.UtcNow;
        if (submission.ExpiresAt <= utcNow)
        {
            return Validate(new SubmissionResult
            {
                Outcome = SubmissionOutcome.PolicyBlocked,
                TransportInstanceId = TransportInstanceId,
                ProviderDiagnostic = "submission_expired",
                PhaseEvidence = "pre_session_expiry_check"
            });
        }

        if (!PrivateSmtpLimits.IsValidFixtureMailbox(submission.Recipient.Address, requireInvalidTld: true, out string rcptAddress))
        {
            return Validate(new SubmissionResult
            {
                Outcome = SubmissionOutcome.PolicyBlocked,
                TransportInstanceId = TransportInstanceId,
                ProviderDiagnostic = "non_invalid_recipient_domain_rejected",
                PhaseEvidence = "pre_session_domain_guard"
            });
        }

        if (!PrivateSmtpLimits.IsValidFixtureMailbox(envelopeSender, requireInvalidTld: false, out string mailFromAddress))
        {
            return Validate(new SubmissionResult
            {
                Outcome = SubmissionOutcome.NotAcceptedPermanent,
                TransportInstanceId = TransportInstanceId,
                ProviderDiagnostic = "invalid_envelope_sender",
                PhaseEvidence = "pre_session_sender_check"
            });
        }

        if (submission.RenderedMime.Length > PrivateSmtpLimits.MaxDataBytes)
        {
            return Validate(new SubmissionResult
            {
                Outcome = SubmissionOutcome.NotAcceptedPermanent,
                TransportInstanceId = TransportInstanceId,
                ProviderDiagnostic = "mime_exceeds_256kib_limit",
                PhaseEvidence = "pre_session_size_check"
            });
        }

        if (PrivateSmtpLimits.HasBareCrOrLf(submission.RenderedMime))
        {
            return Validate(new SubmissionResult
            {
                Outcome = SubmissionOutcome.NotAcceptedPermanent,
                TransportInstanceId = TransportInstanceId,
                ProviderDiagnostic = "bare_cr_or_lf_rejected",
                PhaseEvidence = "pre_session_smuggling_check"
            });
        }

        if (IsTainted)
        {
            return Validate(new SubmissionResult
            {
                Outcome = SubmissionOutcome.Unknown,
                TransportInstanceId = TransportInstanceId,
                ProviderDiagnostic = "session_tainted_ambiguous",
                PhaseEvidence = "tainted_session_guard"
            });
        }

        // 1. Await 220 greeting
        SmtpReply? greeting = await ReadReplyAsync("greeting", cancellationToken).ConfigureAwait(false);
        if (greeting is null)
        {
            return PreCommitDisconnect("smtp_greeting_disconnect");
        }

        if (greeting.Code != 220)
        {
            return MapErrorReply(greeting, "smtp_greeting");
        }

        State = SmtpSessionState.Connected;

        // 2. EHLO
        SmtpReply? ehlo = await SendCommandAsync("EHLO mailer-client.invalid", "ehlo", cancellationToken).ConfigureAwait(false);
        if (ehlo is null)
        {
            return PreCommitDisconnect("smtp_ehlo_disconnect");
        }

        if (ehlo.Code != 250)
        {
            return MapErrorReply(ehlo, "smtp_ehlo");
        }

        State = SmtpSessionState.Greeted;

        // 3. MAIL FROM
        SmtpReply? mailFrom = await SendCommandAsync(
            $"MAIL FROM:<{mailFromAddress}> SIZE={submission.RenderedMime.Length}",
            "mail_from",
            cancellationToken).ConfigureAwait(false);
        if (mailFrom is null)
        {
            return PreCommitDisconnect("smtp_mail_from_disconnect");
        }

        if (mailFrom.Code != 250)
        {
            return MapErrorReply(mailFrom, "smtp_mail_from");
        }

        State = SmtpSessionState.MailFrom;

        // 4. RCPT TO (single recipient)
        SmtpReply? rcptTo = await SendCommandAsync(
            $"RCPT TO:<{rcptAddress}>",
            "rcpt_to",
            cancellationToken).ConfigureAwait(false);
        if (rcptTo is null)
        {
            return PreCommitDisconnect("smtp_rcpt_to_disconnect");
        }

        if (rcptTo.Code != 250)
        {
            return MapErrorReply(rcptTo, "smtp_rcpt_to");
        }

        State = SmtpSessionState.RcptTo;

        // 5. DATA
        SmtpReply? dataPrompt = await SendCommandAsync("DATA", "data_prompt", cancellationToken).ConfigureAwait(false);
        if (dataPrompt is null)
        {
            return PreCommitDisconnect("smtp_data_prompt_disconnect");
        }

        if (dataPrompt.Code != 354)
        {
            return MapErrorReply(dataPrompt, "smtp_data_prompt");
        }

        State = SmtpSessionState.DataBody;

        // 6. Stream dot-stuffed MIME body, then <CRLF>.<CRLF>
        try
        {
            byte[] stuffed = DotStuffMime(submission.RenderedMime);
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            writeCts.CancelAfter(_phaseTimeout);
            await _stream.WriteAsync(stuffed, writeCts.Token).ConfigureAwait(false);

            // Transition to CommitPending immediately as terminating dot is written.
            State = SmtpSessionState.CommitPending;
            await _stream.WriteAsync(".\r\n"u8.ToArray(), writeCts.Token).ConfigureAwait(false);
            await _stream.FlushAsync(writeCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            if (State == SmtpSessionState.CommitPending)
            {
                State = SmtpSessionState.AmbiguousUnknown;
                return Validate(new SubmissionResult
                {
                    Outcome = SubmissionOutcome.Unknown,
                    TransportInstanceId = TransportInstanceId,
                    ProviderDiagnostic = "post_dot_write_fault",
                    PhaseEvidence = "smtp_commit_pending_fault"
                });
            }

            State = SmtpSessionState.Disconnected;
            return PreCommitDisconnect("smtp_data_body_disconnect");
        }

        // 7. Await terminal 250 / 4xx / 5xx in CommitPending
        SmtpReply? commitReply = await ReadReplyAsync("commit_pending", cancellationToken).ConfigureAwait(false);
        if (commitReply is null)
        {
            State = SmtpSessionState.AmbiguousUnknown;
            return Validate(new SubmissionResult
            {
                Outcome = SubmissionOutcome.Unknown,
                TransportInstanceId = TransportInstanceId,
                ProviderDiagnostic = "post_data_eof_or_timeout",
                PhaseEvidence = "smtp_commit_pending_unknown"
            });
        }

        if (commitReply.Code == 250)
        {
            State = SmtpSessionState.Accepted250;
            return Validate(new SubmissionResult
            {
                Outcome = SubmissionOutcome.AcceptedByTransport,
                TransportInstanceId = TransportInstanceId,
                TransportReceiptId = ExtractReceiptToken(commitReply.LastLine),
                PhaseEvidence = "smtp_data_250"
            });
        }

        State = SmtpSessionState.Rejected;
        return MapErrorReply(commitReply, "smtp_data_commit");
    }

    public async Task QuitAsync(CancellationToken cancellationToken = default)
    {
        if (IsTainted || State is SmtpSessionState.Closed or SmtpSessionState.Disconnected)
        {
            return;
        }

        try
        {
            _ = await SendCommandAsync("QUIT", "quit", cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        State = SmtpSessionState.Closed;
    }

    private async Task<SmtpReply?> SendCommandAsync(
        string command,
        string phase,
        CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(command + "\r\n");
        if (bytes.Length - 2 > PrivateSmtpLimits.MaxCommandLineBytes)
        {
            throw new ArgumentException($"Command exceeds {PrivateSmtpLimits.MaxCommandLineBytes} bytes.", nameof(command));
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(_phaseTimeout);
            await _stream.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
            await _stream.FlushAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            return null;
        }

        return await ReadReplyAsync(phase, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SmtpReply?> ReadReplyAsync(string _, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        int? expectedCode = null;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(_phaseTimeout);

            while (lines.Count < PrivateSmtpLimits.MaxMultiLineReplyLines)
            {
                PrivateSmtpServerSession.LineReadResult result = await PrivateSmtpServerSession.ReadCrlfLineAsync(
                    _stream,
                    PrivateSmtpLimits.MaxReplyLineBytes,
                    cts.Token).ConfigureAwait(false);

                if (result.IsEof || result.TooLong || result.BareLineEnding || result.Line is null)
                {
                    return null;
                }

                string line = result.Line;
                if (line.Length < 3 || !int.TryParse(line[..3], out int code) || code < 100 || code > 599)
                {
                    return null;
                }

                if (expectedCode is null)
                {
                    expectedCode = code;
                }
                else if (expectedCode.Value != code)
                {
                    return null;
                }

                lines.Add(line);
                if (line.Length == 3 || line[3] == ' ')
                {
                    return new SmtpReply(code, lines[^1]);
                }

                if (line[3] != '-')
                {
                    return null;
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            return null;
        }
    }

    private SubmissionResult PreCommitDisconnect(string phaseEvidence)
    {
        State = SmtpSessionState.Disconnected;
        return Validate(new SubmissionResult
        {
            Outcome = SubmissionOutcome.NotAcceptedTransient,
            TransportInstanceId = TransportInstanceId,
            ProviderDiagnostic = "pre_commit_disconnect_or_timeout",
            PhaseEvidence = phaseEvidence
        });
    }

    private static SubmissionResult MapErrorReply(SmtpReply reply, string phaseEvidence)
    {
        SubmissionOutcome outcome = reply.Code is >= 400 and < 500
            ? SubmissionOutcome.NotAcceptedTransient
            : SubmissionOutcome.NotAcceptedPermanent;

        string diagnostic = reply.LastLine.Length > SubmissionResult.Invariants.MaxDiagnosticLength
            ? reply.LastLine[..SubmissionResult.Invariants.MaxDiagnosticLength]
            : reply.LastLine;

        return Validate(new SubmissionResult
        {
            Outcome = outcome,
            TransportInstanceId = TransportInstanceId,
            ProviderDiagnostic = diagnostic,
            PhaseEvidence = phaseEvidence
        });
    }

    private static string ExtractReceiptToken(string lastLine)
    {
        const string marker = "queued as ";
        int idx = lastLine.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            string token = lastLine[(idx + marker.Length)..].Trim();
            if (!string.IsNullOrWhiteSpace(token))
            {
                return token;
            }
        }

        return "smtp-250-" + Math.Abs(lastLine.GetHashCode(StringComparison.Ordinal)).ToString("X8");
    }

    private static byte[] DotStuffMime(byte[] rawMime)
    {
        string text = Encoding.UTF8.GetString(rawMime);
        var sb = new StringBuilder(text.Length + 16);
        int i = 0;

        while (i < text.Length)
        {
            int crlf = text.IndexOf("\r\n", i, StringComparison.Ordinal);
            string line = crlf < 0 ? text[i..] : text[i..crlf];
            if (line.StartsWith('.'))
            {
                sb.Append('.');
            }

            sb.Append(line);
            sb.Append("\r\n");

            if (crlf < 0)
            {
                break;
            }

            i = crlf + 2;
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static SubmissionResult Validate(SubmissionResult result)
    {
        SubmissionResult.Invariants.Validate(result);
        return result;
    }

    private sealed record SmtpReply(int Code, string LastLine);
}
