using System.Diagnostics;
using Xunit;

namespace Mailer.Tests;

public sealed class PortalPreflightVerifierTests
{
    [Fact]
    public async Task PortalEvidenceAndPowerShellFixtureTests_PassWithoutSkipping()
    {
        DirectoryInfo? service = new(AppContext.BaseDirectory);
        while (service is not null && !File.Exists(Path.Combine(service.FullName, "Mailer.sln")))
            service = service.Parent;
        Assert.NotNull(service);
        var testFile = Path.Combine(service!.FullName, "scripts", "tests", "verify-portal-evidence.test.cjs");
        Assert.True(File.Exists(testFile), "Portal verifier regression test fixture missing.");
        var start = new ProcessStartInfo
        {
            FileName = "node",
            WorkingDirectory = service.FullName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("--test");
        start.ArgumentList.Add("--test-reporter=tap");
        start.ArgumentList.Add(testFile);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Node.js is required for the portal verifier regression tests.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            throw;
        }
        var output = await stdout + await stderr;
        Assert.True(process.ExitCode == 0, output);
        Assert.Contains("# fail 0", output, StringComparison.Ordinal);
        Assert.Contains("# skipped 0", output, StringComparison.Ordinal);
    }
}
