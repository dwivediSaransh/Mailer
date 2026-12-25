using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Mailer.Tests.Fixtures;

/// <summary>
/// MLR-0099: private loopback SMTP fixture. A scripted SMTP server bound to 127.0.0.1 only,
/// driven by an explicit reply script so a test can exercise the 250 happy path, 4xx temporary
/// failures, 5xx permanent rejections and a forced close without a 221 farewell. Every reply comes
/// from the script; the fixture never opens an outbound connection and never resolves a public name.
/// </summary>
public sealed class ScriptedSmtpFixture : IAsyncDisposable
{
    private const string DefaultGreeting = "220 mailer-test.local ESMTP scripted fixture";

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, Queue<SmtpScriptedStep>> _script;
    private readonly List<TcpClient> _clients = new();
    private readonly List<string> _commands = new();
    private readonly object _gate = new();
    private Task? _acceptLoop;
    private bool _disposed;

    /// <summary>Creates the fixture, binds it to loopback port 0 and starts accepting clients.</summary>
    public static ScriptedSmtpFixture Create(params SmtpScriptedStep[] steps) => new(steps);

    /// <summary>Creates the fixture, binds it to loopback port 0 and starts accepting clients.</summary>
    public ScriptedSmtpFixture(IEnumerable<SmtpScriptedStep> steps)
    {
        if (steps is null)
        {
            throw new ArgumentNullException(nameof(steps));
        }

        _script = new Dictionary<string, Queue<SmtpScriptedStep>>(StringComparer.OrdinalIgnoreCase);

        foreach (SmtpScriptedStep step in steps)
        {
            if (step is null)
            {
                throw new ArgumentException("A scripted step cannot be null.", nameof(steps));
            }

            if (string.IsNullOrWhiteSpace(step.Command))
            {
                throw new ArgumentException("A scripted step requires a command.", nameof(steps));
            }

            if (!IsReply(step.Response))
            {
                throw new ArgumentException(
                    $"The scripted reply for '{step.Command}' must start with a three-digit SMTP reply code.",
                    nameof(steps));
            }

            if (!_script.TryGetValue(step.Command, out Queue<SmtpScriptedStep>? queue))
            {
                queue = new Queue<SmtpScriptedStep>();
                _script[step.Command] = queue;
            }

            queue.Enqueue(step);
        }

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public IPEndPoint EndPoint => (IPEndPoint)_listener.LocalEndpoint;

    public IPAddress BindAddress => ((IPEndPoint)_listener.LocalEndpoint).Address;

    public int Port => EndPoint.Port;

    public IReadOnlyList<string> Commands
    {
        get
        {
            lock (_gate)
            {
                return _commands.ToArray();
            }
        }
    }

    public string? LastData { get; private set; }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();

        try
        {
            _listener.Stop();
        }
        catch (ObjectDisposedException)
        {
        }

        lock (_gate)
        {
            foreach (TcpClient client in _clients)
            {
                try
                {
                    client.Close();
                }
                catch (SocketException)
                {
                }
            }

            _clients.Clear();
        }

        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }

        _cts.Dispose();
    }

    public async Task<ScriptedSmtpClient> ConnectAsync()
    {
        TcpClient client = new(AddressFamily.InterNetwork) { NoDelay = true };
        await client.ConnectAsync(EndPoint).ConfigureAwait(false);
        var scripted = new ScriptedSmtpClient(client, client.GetStream());
        await scripted.ConnectAsync().ConfigureAwait(false);
        return scripted;
    }

    private Dictionary<string, Queue<SmtpScriptedStep>> SnapshotScript()
    {
        lock (_gate)
        {
            var snapshot = new Dictionary<string, Queue<SmtpScriptedStep>>(StringComparer.OrdinalIgnoreCase);

            foreach (KeyValuePair<string, Queue<SmtpScriptedStep>> entry in _script)
            {
                snapshot[entry.Key] = new Queue<SmtpScriptedStep>(entry.Value);
            }

            return snapshot;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            lock (_gate)
            {
                _clients.Add(client);
            }

            _ = Task.Run(() => HandleClientAsync(client, SnapshotScript(), ct));
        }
    }

    private async Task HandleClientAsync(
        TcpClient client,
        Dictionary<string, Queue<SmtpScriptedStep>> script,
        CancellationToken ct)
    {
        try
        {
            client.NoDelay = true;

            using NetworkStream stream = client.GetStream();
            var reader = new StreamReader(
                stream,
                Encoding.ASCII,
                detectEncodingFromByteOrderMarks: false,
                bufferSize: 1024,
                leaveOpen: true);
            var writer = new StreamWriter(
                stream,
                Encoding.ASCII,
                bufferSize: 1024,
                leaveOpen: true)
            {
                NewLine = "\r\n",
                AutoFlush = true
            };

            await WriteReplyAsync(writer, [DefaultGreeting], ct).ConfigureAwait(false);

            string? data = null;
            bool inData = false;
            string[]? pendingReply = null;

            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);

                if (line is null)
                {
                    break;
                }

                if (inData)
                {
                    if (line == ".")
                    {
                        inData = false;
                        LastData = data;

                        if (pendingReply is { Length: > 0 })
                        {
                            await WriteReplyAsync(writer, pendingReply, ct).ConfigureAwait(false);
                            pendingReply = null;
                        }
                    }
                    else
                    {
                        data = data is null ? line : data + "\r\n" + line;
                    }

                    continue;
                }

                RecordCommand(line);
                string verb = CommandVerb(line);
                SmtpScriptedStep? step = TryTakeStep(script, verb, out string[]? reply);

                if (step is null)
                {
                    reply = DefaultReply(verb);
                }

                if (step?.Close == SmtpCloseBehavior.Immediate)
                {
                    break;
                }

                string[] lines = reply!;

                if (lines[0].StartsWith("354", StringComparison.Ordinal))
                {
                    // Send the accept reply first; any further scripted lines belong after the
                    // body terminator so they can never be mistaken for DATA content.
                    await WriteReplyAsync(writer, [lines[0]], ct).ConfigureAwait(false);
                    inData = true;
                    data = null;
                    pendingReply = lines[1..];
                }
                else
                {
                    await WriteReplyAsync(writer, lines, ct).ConfigureAwait(false);
                }

                if (verb == "QUIT")
                {
                    break;
                }

                if (step?.Close == SmtpCloseBehavior.AfterResponse)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
        finally
        {
            try
            {
                client.Close();
            }
            catch (SocketException)
            {
            }
        }
    }

    private static SmtpScriptedStep? TryTakeStep(
        Dictionary<string, Queue<SmtpScriptedStep>> script,
        string verb,
        out string[]? reply)
    {
        if (!script.TryGetValue(verb, out Queue<SmtpScriptedStep>? queue) || queue.Count == 0)
        {
            reply = null;
            return null;
        }

        SmtpScriptedStep step = queue.Dequeue();
        reply = step.Response.ToArray();
        return step;
    }

    private static string CommandVerb(string line)
    {
        foreach (string multiWord in new[] { "MAIL FROM", "RCPT TO" })
        {
            if (line.Equals(multiWord, StringComparison.OrdinalIgnoreCase)
                || line.StartsWith(multiWord + " ", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith(multiWord + ":", StringComparison.OrdinalIgnoreCase))
            {
                return multiWord;
            }
        }

        int separator = line.IndexOf(' ');
        return (separator < 0 ? line : line[..separator]).ToUpperInvariant();
    }

    private static string[] DefaultReply(string verb) => verb switch
    {
        "EHLO" or "HELO" => ["250 mailer-test.local ESMTP"],
        "MAIL FROM" => ["250 2.1.0 OK"],
        "RCPT TO" => ["250 2.1.5 OK"],
        "DATA" => ["354 End data with <CR><LF>.<CR><LF>"],
        "RSET" => ["250 2.0.0 Reset state"],
        "NOOP" => ["250 2.0.0 OK"],
        "VRFY" => ["252 2.5.2 Cannot VRFY user"],
        "QUIT" => ["221 2.0.0 Bye"],
        _ => ["502 5.5.2 Command not implemented"]
    };

    private static Task WriteReplyAsync(
        StreamWriter writer,
        IReadOnlyList<string> lines,
        CancellationToken ct)
    {
        foreach (string line in lines)
        {
            writer.WriteLine(line);
        }

        writer.Flush();
        return Task.CompletedTask;
    }

    private void RecordCommand(string line)
    {
        lock (_gate)
        {
            _commands.Add(line);
        }
    }

    private static bool IsReply(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0)
        {
            return false;
        }

        string first = lines[0];
        return first.Length >= 4
            && first[0] is >= '0' and <= '9'
            && first[1] is >= '0' and <= '9'
            && first[2] is >= '0' and <= '9'
            && first[3] is ' ' or '-';
    }
}

/// <summary>
/// One scripted SMTP reply. <see cref="SmtpCloseBehavior.AfterResponse"/> closes the connection
/// right after the scripted reply (without a 221 farewell when the reply is not QUIT), and
/// <see cref="SmtpCloseBehavior.Immediate"/> drops the connection before replying.
/// </summary>
public sealed record SmtpScriptedStep(
    string Command,
    IReadOnlyList<string> Response,
    SmtpCloseBehavior Close = SmtpCloseBehavior.None);

/// <summary>How the scripted server ends the connection for a step.</summary>
public enum SmtpCloseBehavior
{
    None,
    AfterResponse,
    Immediate,
}

/// <summary>Thrown when the scripted server closes the connection before a complete reply.</summary>
public sealed class ScriptedSmtpDisconnectedException : Exception
{
    public ScriptedSmtpDisconnectedException(string message) : base(message)
    {
    }

    public ScriptedSmtpDisconnectedException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>Minimal loopback SMTP client used by the fixture tests; it never leaves the socket.</summary>
public sealed class ScriptedSmtpClient : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));
    private bool _disposed;

    internal ScriptedSmtpClient(TcpClient client, NetworkStream stream)
    {
        _client = client;
        _reader = new StreamReader(
            stream,
            Encoding.ASCII,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 1024,
            leaveOpen: true);
        _writer = new StreamWriter(
            stream,
            Encoding.ASCII,
            bufferSize: 1024,
            leaveOpen: true)
        {
            NewLine = "\r\n",
            AutoFlush = true
        };
    }

    public IReadOnlyList<string> Greeting { get; private set; } = Array.Empty<string>();

    /// <summary>Consumes and validates the server's 220 greeting.</summary>
    public async Task ConnectAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);

        IReadOnlyList<string> reply = await ReadReplyAsync(linked.Token).ConfigureAwait(false);

        if (!reply[0].StartsWith("220", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The scripted server did not send a 220 greeting, got '{string.Join(" ", reply)}'.");
        }

        Greeting = reply;
    }

    public async Task<IReadOnlyList<string>> CommandAsync(string command)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);
        _writer.Write(command + "\r\n");
        _writer.Flush();
        return await ReadReplyAsync(linked.Token).ConfigureAwait(false);
    }

    /// <summary>Sends a full message through DATA and returns the final reply.</summary>
    public async Task<IReadOnlyList<string>> SendMessageAsync(string payload)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);

        IReadOnlyList<string> dataReply = await CommandAsync("DATA").ConfigureAwait(false);
        if (!dataReply[0].StartsWith("354", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"DATA did not accept the message, got '{string.Join(" ", dataReply)}'.");
        }

        string normalized = string.Join("\r\n", payload.Replace("\r\n", "\n").Split('\n').Select(line => line.TrimEnd('\r')));
        _writer.Write(normalized + "\r\n.\r\n");
        _writer.Flush();
        return await ReadReplyAsync(linked.Token).ConfigureAwait(false);
    }

    /// <summary>Returns false when the peer closed the connection before a complete reply.</summary>
    public async Task<bool> WaitForDisconnectAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);

        try
        {
            await ReadReplyAsync(linked.Token).ConfigureAwait(false);
            return false;
        }
        catch (ScriptedSmtpDisconnectedException)
        {
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<IReadOnlyList<string>> ReadReplyAsync(CancellationToken ct)
    {
        var lines = new List<string>();

        while (true)
        {
            string? line;

            try
            {
                line = await _reader.ReadLineAsync(ct).ConfigureAwait(false);
            }
            catch (IOException ex) when (ex.InnerException is SocketException)
            {
                throw new ScriptedSmtpDisconnectedException(
                    "The scripted SMTP server closed the connection before completing the reply.", ex);
            }
            catch (SocketException ex)
            {
                throw new ScriptedSmtpDisconnectedException(
                    "The scripted SMTP server closed the connection before completing the reply.", ex);
            }

            if (line is null)
            {
                throw new ScriptedSmtpDisconnectedException(
                    "The scripted SMTP server closed the connection before completing the reply.");
            }

            lines.Add(line);

            if (line.Length >= 4 && line[3] == ' ')
            {
                return lines;
            }

            if (line.Length < 4)
            {
                throw new ScriptedSmtpDisconnectedException($"Malformed SMTP reply line: '{line}'.");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            _client.Close();
        }
        catch (SocketException)
        {
        }

        _timeout.Dispose();
    }
}