using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace Mailer.Tests.Fixtures;

/// <summary>
/// Disposable PostgreSQL instance for tests. Either an explicit disposable connection from
/// MAILER_POSTGRES_TEST_CONNECTION, or a private container started with the local Docker CLI
/// on loopback with a throwaway password. No production configuration is used, no live mail
/// is sent, and the container is removed on dispose. Fails loudly when neither is available.
/// </summary>
public sealed class PostgresFixture : IAsyncDisposable
{
    public const string ConnectionStringEnvironmentVariable = "MAILER_POSTGRES_TEST_CONNECTION";

    private const string ContainerImage = "postgres:16-alpine";
    private const string DatabaseName = "mailer_test";
    private const string Username = "postgres";
    private static readonly TimeSpan ReadinessTimeout = TimeSpan.FromSeconds(120);

    private readonly string? _containerId;
    private readonly string? _dataDirectory;
    private readonly Process? _serverProcess;

    private PostgresFixture(string? containerId, string? dataDirectory, Process? serverProcess, string connectionString)
    {
        _containerId = containerId;
        _dataDirectory = dataDirectory;
        _serverProcess = serverProcess;
        ConnectionString = connectionString;
    }

    public string ConnectionString { get; }

    public static async Task<PostgresFixture> StartAsync(
        string? explicitConnectionString = null,
        CancellationToken cancellationToken = default)
    {
        var configured = string.IsNullOrWhiteSpace(explicitConnectionString)
            ? Environment.GetEnvironmentVariable(ConnectionStringEnvironmentVariable)
            : explicitConnectionString;

        if (!string.IsNullOrWhiteSpace(configured))
        {
            await using var probe = new NpgsqlConnection(configured!);
            await probe.OpenAsync(cancellationToken);
            return new PostgresFixture(null, null, null, configured!);
        }

        var docker = TryFindDockerExecutable();
        if (docker is not null)
        {
            return await StartContainerAsync(docker, cancellationToken);
        }

        return await StartLocalClusterAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(_containerId))
        {
            await RemoveContainerAsync("docker", _containerId);
            return;
        }

        TryStopServer(_serverProcess);

        if (string.IsNullOrEmpty(_dataDirectory))
        {
            return;
        }

        var bindir = ResolvePostgresBinDirectory();
        if (bindir is not null)
        {
            await RunAsync(
                Path.Combine(bindir, "pg_ctl.exe"),
                new[] { "-D", _dataDirectory, "-m", "immediate", "stop" },
                CancellationToken.None);
        }

        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // The data directory is disposable; a leftover temp copy is not a leak of consequence.
        }
    }

    private static async Task<PostgresFixture> StartContainerAsync(string docker, CancellationToken cancellationToken)
    {
        var containerId = $"mailer-test-{Guid.NewGuid():N}";
        var password = Guid.NewGuid().ToString("N");

        try
        {
            var run = await RunDockerAsync(
                docker,
                new[]
                {
                    "run", "--detach", "--rm", "--name", containerId,
                    "--label", "com.coefficiant.mailer.disposable-test=true",
                    "--publish", "127.0.0.1::5432",
                    "--env", $"POSTGRES_PASSWORD={password}",
                    "--env", $"POSTGRES_DB={DatabaseName}",
                    ContainerImage
                },
                cancellationToken);

            if (run.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"PostgreSQL test fixture unavailable: 'docker run' failed with exit {run.ExitCode}: {run.StandardError.Trim()}");
            }

            var port = await GetMappedPortAsync(docker, containerId, cancellationToken);
            var connectionString =
                $"Host=127.0.0.1;Port={port};Database={DatabaseName};Username={Username};Password={password};Timeout=5";

            await WaitUntilReadyAsync(docker, containerId, cancellationToken);
            return new PostgresFixture(containerId, null, null, connectionString);
        }
        catch
        {
            await RemoveContainerAsync(docker, containerId);
            throw;
        }
    }

    private static async Task RemoveContainerAsync(string docker, string containerId)
    {
        var result = await RunDockerAsync(docker, new[] { "rm", "-f", "-v", containerId }, CancellationToken.None);
        if (result.ExitCode != 0 &&
            !result.StandardError.Contains("No such container", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"PostgreSQL test container cleanup failed for {containerId}: {result.StandardError.Trim()}");
        }
    }

    private static async Task<int> GetMappedPortAsync(string docker, string containerId, CancellationToken cancellationToken)
    {
        var result = await RunDockerAsync(docker, new[] { "port", containerId, "5432/tcp" }, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"PostgreSQL test fixture unavailable: 'docker port' failed: {result.StandardError.Trim()}");
        }

        var line = result.StandardOutput.Split('\n').FirstOrDefault(l => l.Contains(':'));
        if (line is null || !int.TryParse(line.Substring(line.LastIndexOf(':') + 1), out var port))
        {
            throw new InvalidOperationException($"PostgreSQL test fixture unavailable: could not parse mapped port from '{line}'.");
        }

        return port;
    }

    private static async Task WaitUntilReadyAsync(string docker, string containerId, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + ReadinessTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var ready = await RunDockerAsync(
                docker,
                new[] { "exec", containerId, "pg_isready", "-U", Username, "-d", DatabaseName },
                cancellationToken);

            if (ready.ExitCode == 0)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        throw new InvalidOperationException(
            $"PostgreSQL test fixture unavailable: container {containerId} did not become ready within {ReadinessTimeout.TotalSeconds}s.");
    }

    private static string? TryFindDockerExecutable()
    {
        try
        {
            var start = new ProcessStartInfo("docker", "info")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            using var process = Process.Start(start);
            if (process is null)
            {
                return null;
            }

            process.WaitForExit();
            return process.ExitCode == 0 ? "docker" : null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static async Task<PostgresFixture> StartLocalClusterAsync(CancellationToken cancellationToken)
    {
        var bindir = ResolvePostgresBinDirectory();
        if (bindir is null)
        {
            throw new InvalidOperationException(
                "PostgreSQL test fixture unavailable: neither Docker nor a local PostgreSQL installation was found. " +
                $"Set {ConnectionStringEnvironmentVariable} to an explicit disposable connection instead.");
        }

        var dataDirectory = Path.Combine(Path.GetTempPath(), "mailer-pg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDirectory);
        var port = GetFreePort();

        var initdb = await RunAsync(
            Path.Combine(bindir, "initdb.exe"),
            new[] { "-D", dataDirectory, "-A", "trust", "--no-locale", "-E", "UTF8" },
            cancellationToken);
        if (initdb.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"PostgreSQL test fixture unavailable: 'initdb' failed with exit {initdb.ExitCode}: {initdb.StandardError.Trim()}");
        }

        var server = StartServer(bindir, dataDirectory, port);
        var currentUser = Environment.UserName;
        var startupConnectionString = $"Host=127.0.0.1;Port={port};Database=postgres;Username={currentUser};Timeout=5";
        try
        {
            await WaitForServerAsync(server, port, startupConnectionString, cancellationToken);

            // initdb creates the superuser for the Windows account that ran it; the fixture uses a
            // dedicated postgres role so the connection string is portable.
            await using (var admin = new NpgsqlConnection(startupConnectionString))
            {
                await admin.OpenAsync(cancellationToken);
                await using var createRole = new NpgsqlCommand(
                    "CREATE ROLE postgres LOGIN SUPERUSER;", admin);
                try
                {
                    await createRole.ExecuteNonQueryAsync(cancellationToken);
                }
                catch (PostgresException exception) when (exception.SqlState == "42710")
                {
                    // Role already exists.
                }
            }

            var connectionString = $"Host=127.0.0.1;Port={port};Database=postgres;Username=postgres;Timeout=5";
            await using var probe = new NpgsqlConnection(connectionString);
            await probe.OpenAsync(cancellationToken);
            await using var createDatabase = new NpgsqlCommand($"CREATE DATABASE {DatabaseName};", probe);
            await createDatabase.ExecuteNonQueryAsync(cancellationToken);

            return new PostgresFixture(null, dataDirectory, server,
                $"Host=127.0.0.1;Port={port};Database={DatabaseName};Username=postgres;Timeout=5");
        }
        catch
        {
            TryStopServer(server);
            throw;
        }
    }

    private static Process StartServer(string bindir, string dataDirectory, int port)
    {
        var start = new ProcessStartInfo(Path.Combine(bindir, "postgres.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        start.ArgumentList.Add("-D");
        start.ArgumentList.Add(dataDirectory);
        start.ArgumentList.Add("-p");
        start.ArgumentList.Add(port.ToString());
        start.ArgumentList.Add("-k");
        start.ArgumentList.Add(dataDirectory);

        var process = Process.Start(start)
            ?? throw new InvalidOperationException("PostgreSQL test fixture unavailable: could not start 'postgres.exe'.");

        // Drain the pipes so the server never blocks on a full buffer, and so the test host does not
        // inherit the console handles of the child.
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();

        return process;
    }

    private static async Task WaitForServerAsync(
        Process server,
        int port,
        string startupConnectionString,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            if (server.HasExited)
            {
                throw new InvalidOperationException(
                    $"PostgreSQL test fixture unavailable: the temporary server exited with code {server.ExitCode}.");
            }

            try
            {
                await using var probe = new NpgsqlConnection(startupConnectionString);
                await probe.OpenAsync(cancellationToken);
                return;
            }
            catch (NpgsqlException)
            {
                await Task.Delay(250, cancellationToken);
            }
        }

        throw new InvalidOperationException("PostgreSQL test fixture unavailable: the temporary server did not become ready within 60s.");
    }

    private static void TryStopServer(Process? server)
    {
        if (server is null || server.HasExited)
        {
            return;
        }

        try
        {
            server.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
    }

    private static string? ResolvePostgresBinDirectory()
    {
        var candidates = new List<string>();

        var postgresqlRoot = Environment.GetEnvironmentVariable("POSTGRESQL");
        if (!string.IsNullOrWhiteSpace(postgresqlRoot))
        {
            candidates.Add(Path.Combine(postgresqlRoot, "bin"));
        }

        foreach (var root in new[] { @"C:\Program Files\PostgreSQL", @"C:\Program Files (x86)\PostgreSQL" })
        {
            if (Directory.Exists(root))
            {
                candidates.AddRange(Directory.GetDirectories(root)
                    .Where(directory => Directory.Exists(Path.Combine(directory, "bin")))
                    .Select(directory => Path.Combine(directory, "bin")));
            }
        }

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            if (!string.IsNullOrWhiteSpace(directory))
            {
                candidates.Add(directory);
            }
        }

        return candidates.FirstOrDefault(directory =>
            File.Exists(Path.Combine(directory, "initdb.exe")) &&
            File.Exists(Path.Combine(directory, "pg_ctl.exe")));
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunAsync(
        string fileName,
        string[] arguments,
        CancellationToken cancellationToken,
        bool captureOutput = true)
    {
        var start = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false
        };

        if (captureOutput)
        {
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
        }

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"PostgreSQL test fixture unavailable: could not start '{fileName}'.");

        var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken).GetAwaiter().GetResult();
        var standardError = process.StandardError.ReadToEndAsync(cancellationToken).GetAwaiter().GetResult();
        await process.WaitForExitAsync(cancellationToken);

        return (process.ExitCode, standardOutput, standardError);
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunDockerAsync(
        string docker,
        string[] arguments,
        CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(docker)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"PostgreSQL test fixture unavailable: could not start '{docker}'.");

        var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken).GetAwaiter().GetResult();
        var standardError = process.StandardError.ReadToEndAsync(cancellationToken).GetAwaiter().GetResult();
        await process.WaitForExitAsync(cancellationToken);

        return (process.ExitCode, standardOutput, standardError);
    }
}