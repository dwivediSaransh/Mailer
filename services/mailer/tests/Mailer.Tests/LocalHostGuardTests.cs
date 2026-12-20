using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Hosting;
using Mailer.Worker.Hosting;
using Xunit;

using ApiGate = Mailer.Api.Hosting.LocalHostStartupGate;
using ApiAuthorization = Mailer.Api.Hosting.LocalHostStartupAuthorization;
using WorkerGate = Mailer.Worker.Hosting.LocalHostStartupGate;
using WorkerAuthorization = Mailer.Worker.Hosting.LocalHostStartupAuthorization;

namespace Mailer.Tests;

/// <summary>
/// MLR-0027: both composition roots reject unsafe local configuration at startup, before
/// any adapter or provider is constructed, and only authorize fake/private fixtures with
/// synthetic senders and recipients. The gate types under test are the exact code the hosts
/// call from Program.cs; the process tests prove the hosts actually call it and halt.
/// </summary>
public sealed class LocalHostGuardTests
{
    private const string ApiAssembly = "Mailer.Api";

    private const string WorkerAssembly = "Mailer.Worker";

    private static IReadOnlyDictionary<string, string?> Config(
        string? runtimeMode = null,
        string? smtpHost = null,
        string? sender = null,
        string? recipients = null,
        string? sesRegion = null,
        string? accessKeyId = null,
        string? secretAccessKey = null) =>
        new Dictionary<string, string?>
        {
            ["Mailer:Transport:RuntimeMode"] = runtimeMode ?? "Local",
            ["Mailer:Transport:SmtpHost"] = smtpHost ?? "127.0.0.1",
            ["Mailer:Transport:SenderAddress"] = sender ?? "news@example.com",
            ["Mailer:Transport:Recipients"] = recipients ?? "alice@example.com",
            ["Mailer:Ses:Region"] = sesRegion,
            ["Mailer:Ses:AccessKeyId"] = accessKeyId,
            ["Mailer:Ses:SecretAccessKey"] = secretAccessKey
        };

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);

        for (int depth = 0; directory is not null && depth < 12; depth++, directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "services", "mailer", "Mailer.sln")))
            {
                return directory.FullName;
            }
        }

        throw new FileNotFoundException("Could not locate services/mailer/Mailer.sln from the test output.");
    }

    private static IReadOnlyDictionary<string, string?> ShippedSettings(string project)
    {
        string path = Path.Combine(
            FindRepositoryRoot(),
            "services",
            "mailer",
            "src",
            project,
            "appsettings.Development.json");

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        Flatten(document.RootElement, string.Empty, values);
        return values;
    }

    private static void Flatten(JsonElement element, string prefix, Dictionary<string, string?> target)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    Flatten(
                        property.Value,
                        prefix.Length == 0 ? property.Name : prefix + ":" + property.Name,
                        target);
                }

                break;

            case JsonValueKind.Array:
                target[prefix] = string.Join(
                    ",",
                    element.EnumerateArray().Select(item => item.GetString() ?? string.Empty));
                break;

            case JsonValueKind.String:
                target[prefix] = element.GetString();
                break;

            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                target[prefix] = element.ToString();
                break;
        }
    }

    private static IReadOnlyDictionary<string, string?> SafeSettings() => new Dictionary<string, string?>
    {
        ["Mailer__Transport__RuntimeMode"] = "Local",
        ["Mailer__Transport__SmtpHost"] = "127.0.0.1",
        ["Mailer__Transport__SenderAddress"] = "news@example.com",
        ["Mailer__Transport__Recipients"] = "alice@example.com,bob@example.net"
    };

    private static IReadOnlyDictionary<string, string?> UnsafePublicSmtp() =>
        new Dictionary<string, string?>(SafeSettings())
        {
            ["Mailer__Transport__SmtpHost"] = "smtp.gmail.com"
        };

    private static IReadOnlyDictionary<string, string?> UnsafeSesRegion() =>
        new Dictionary<string, string?>(SafeSettings())
        {
            ["Mailer__Ses__Region"] = "us-east-1"
        };

    private static IReadOnlyDictionary<string, string?> UnsafeSesCredentials() =>
        new Dictionary<string, string?>(SafeSettings())
        {
            ["Mailer__Ses__AccessKeyId"] = "AKIAEXAMPLE",
            ["Mailer__Ses__SecretAccessKey"] = "secret-not-resolved"
        };

    private static IReadOnlyDictionary<string, string?> UnsafeRemoteMode() =>
        new Dictionary<string, string?>(SafeSettings())
        {
            ["Mailer__Transport__RuntimeMode"] = "Remote"
        };

    private static IReadOnlyDictionary<string, string?> UnsafeRecipient() =>
        new Dictionary<string, string?>(SafeSettings())
        {
            ["Mailer__Transport__Recipients"] = "alice@example.com,ceo@gmail.com"
        };

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static Process StartHost(string assemblyName, IReadOnlyDictionary<string, string?> settings, int? port = null)
    {
        string dll = Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll");
        Assert.True(File.Exists(dll), $"Missing built host assembly: {dll}");

        var startInfo = new ProcessStartInfo("dotnet", $"\"{dll}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory
        };

        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";

        if (port is int resolvedPort)
        {
            startInfo.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{resolvedPort}";
        }

        foreach (KeyValuePair<string, string?> setting in settings)
        {
            startInfo.Environment[setting.Key] = setting.Value ?? string.Empty;
        }

        return Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start host process.");
    }

    private static (int ExitCode, string StdOut, string StdErr) RunToExit(
        Process process,
        int timeoutSeconds = 30)
    {
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();

        bool exited = process.WaitForExit(timeoutSeconds * 1000);
        string output = stdout.GetAwaiter().GetResult();
        string errors = stderr.GetAwaiter().GetResult();

        int exitCode = exited ? process.ExitCode : -1;
        return (exitCode, output, errors);
    }

    // --- API host: shipped defaults are safe local configuration -------------------

    [Fact]
    public void Shipped_Api_Development_settings_authorize_a_local_fixture_transport()
    {
        ApiAuthorization authorization =
            ApiGate.Validate(ShippedSettings("Mailer.Api"));

        Assert.Equal("Local", authorization.RuntimeMode);
        Assert.Equal("127.0.0.1", authorization.SmtpHost);
        Assert.Equal("news@example.com", authorization.SenderAddress);
        Assert.Equal(2, authorization.Recipients.Count);
    }

    [Fact]
    public void Shipped_Worker_Development_settings_authorize_a_local_fixture_transport()
    {
        WorkerAuthorization authorization =
            WorkerGate.Validate(ShippedSettings("Mailer.Worker"));

        Assert.Equal("Local", authorization.RuntimeMode);
        Assert.Equal("127.0.0.1", authorization.SmtpHost);
        Assert.Equal(2, authorization.Recipients.Count);
    }

    // --- API host gate: negative assertions --------------------------------------

    [Theory]
    [InlineData("smtp.gmail.com")]
    [InlineData("smtp.example.com")]
    [InlineData("1.1.1.1")]
    [InlineData("8.8.8.8")]
    [InlineData("203.0.113.10")]
    public void Api_host_gate_rejects_public_smtp_hosts(string smtpHost)
    {
        InvalidOperationException exception =
            Assert.Throws<InvalidOperationException>(() => ApiGate.Validate(Config(smtpHost: smtpHost)));

        Assert.Contains("Mailer local transport validation failed", exception.Message);
        Assert.Contains("nonlocal endpoint", exception.Message);
        Assert.DoesNotContain("AKIA", exception.Message);
    }

    [Theory]
    [InlineData("https://smtp.gmail.com:587/email")]
    [InlineData("smtp gmail.com")]
    public void Api_host_gate_rejects_non_plaintext_or_public_smtp_hosts(string smtpHost)
    {
        InvalidOperationException exception =
            Assert.Throws<InvalidOperationException>(() => ApiGate.Validate(Config(smtpHost: smtpHost)));

        Assert.Contains("Mailer local transport validation failed", exception.Message);
    }

    [Fact]
    public void Api_host_gate_rejects_ses_region_and_credentials_together()
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            ApiGate.Validate(Config(sesRegion: "eu-west-1", accessKeyId: "AKIAEXAMPLE", secretAccessKey: "value")));

        Assert.Contains("real SES endpoint", exception.Message);
        Assert.Contains("SES credentials are configured", exception.Message);
    }

    [Fact]
    public void Api_host_gate_rejects_non_synthetic_recipients_and_senders()
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            ApiGate.Validate(Config(sender: "ceo@gmail.com", recipients: "ceo@gmail.com")));

        Assert.Contains("not a synthetic fixture address", exception.Message);
    }

    [Fact]
    public void Api_host_gate_rejects_remote_runtime_mode()
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            ApiGate.Validate(Config(runtimeMode: "Remote")));

        Assert.Contains("is not a local/test runtime", exception.Message);
    }

    // --- Worker host gate: negative and positive assertions ------------------------

    [Fact]
    public void Worker_host_gate_rejects_ses_credentials_and_public_smtp()
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            WorkerGate.Validate(Config(smtpHost: "smtp.example.com", accessKeyId: "AKIAEXAMPLE")));

        Assert.Contains("nonlocal endpoint", exception.Message);
        Assert.Contains("SES credentials are configured", exception.Message);
    }

    [Fact]
    public void Worker_host_gate_accepts_loopback_private_and_synthetic_fixture()
    {
        WorkerAuthorization authorization = WorkerGate.Validate(
            Config(smtpHost: "10.0.0.5", recipients: "alice@example.com,bob@example.net"));

        Assert.Equal("10.0.0.5", authorization.SmtpHost);
        Assert.Equal(2, authorization.Recipients.Count);
    }

    // --- API host: real process refuses to start (positive/negative wiring) ------

    [Fact]
    public void Api_process_refuses_to_start_with_public_smtp_host_and_never_builds_a_transport()
    {
        using Process process = StartHost(ApiAssembly, UnsafePublicSmtp(), port: GetFreePort());

        (int exitCode, string stdout, string stderr) = RunToExit(process);

        Assert.True(exitCode != 0, $"API host should not start with a public SMTP host (exit {exitCode}).");
        Assert.Contains("Mailer local transport validation failed", stderr);
        Assert.Contains("nonlocal endpoint", stderr);
        Assert.DoesNotContain("Now listening on", stdout);
    }

    [Fact]
    public void Api_process_refuses_to_start_with_ses_region()
    {
        using Process process = StartHost(ApiAssembly, UnsafeSesRegion(), port: GetFreePort());

        (int exitCode, string _, string stderr) = RunToExit(process);

        Assert.True(exitCode != 0, $"API host should not start with an SES region (exit {exitCode}).");
        Assert.Contains("real SES endpoint", stderr);
    }

    [Fact]
    public async Task Api_process_starts_with_safe_local_configuration_and_serves_health()
    {
        int port = GetFreePort();
        using Process process = StartHost(ApiAssembly, SafeSettings(), port);

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            HttpResponseMessage response = await WaitForHealthAsync(client, port, TimeSpan.FromSeconds(20));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            process.WaitForExit(5000);
        }
    }

    // --- Worker host: real process refuses to start (positive/negative wiring) ---

    [Fact]
    public void Worker_process_refuses_to_start_with_ses_credentials()
    {
        using Process process = StartHost(WorkerAssembly, UnsafeSesCredentials());

        (int exitCode, string stdout, string stderr) = RunToExit(process);

        Assert.Equal(2, exitCode);
        Assert.Contains("SES credentials are configured", stderr);
        Assert.Contains("Mailer local transport validation failed", stderr);
        Assert.DoesNotContain("Mailer.Worker host starting", stdout);
    }

    [Fact]
    public void Worker_process_starts_with_safe_local_configuration()
    {
        using Process process = StartHost(WorkerAssembly, SafeSettings());

        (int exitCode, string stdout, string stderr) = RunToExit(process);

        Assert.Equal(0, exitCode);
        Assert.Contains("Mailer.Worker host starting", stdout);
        Assert.Contains("halting safely after local validation", stdout);
        Assert.DoesNotContain("Mailer local transport validation failed", stderr);
    }

    [Fact]
    public void Worker_process_refuses_to_start_with_non_synthetic_recipient()
    {
        using Process process = StartHost(WorkerAssembly, UnsafeRecipient());

        (int exitCode, string stdout, string stderr) = RunToExit(process);

        Assert.Equal(2, exitCode);
        Assert.Contains("not a synthetic fixture address", stderr);
        Assert.DoesNotContain("Mailer.Worker host starting", stdout);
    }

    private static async Task<HttpResponseMessage> WaitForHealthAsync(
        HttpClient client,
        int port,
        TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        Exception? lastError = null;

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using HttpResponseMessage response =
                    await client.GetAsync($"http://127.0.0.1:{port}/health", CancellationToken.None);
                return response;
            }
            catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
            {
                lastError = exception;
                await Task.Delay(200, CancellationToken.None);
            }
        }

        throw new TimeoutException($"API /health did not respond within {timeout}.", lastError);
    }
}