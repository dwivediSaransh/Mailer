<#
.SYNOPSIS
    Publishes a framework-dependent win-x64 .NET 11 Mailer.Feedback.Worker artifact to disposable local output (MLR-0272).

.DESCRIPTION
    Rehearses a disabled Windows worker release locally without registering, starting,
    or deploying any Windows service and without creating an AWS or database client.
    Produces a framework-dependent win-x64 net11.0 publish output in a disposable
    directory, records SHA-256 digests and runtime prerequisites in publish-manifest.json,
    and optionally rehearses disabled startup against the published executable.

.PARAMETER ProjectPath
    Path to Mailer.Feedback.Worker.csproj, relative to services/mailer or absolute.

.PARAMETER Configuration
    Build configuration. Default: Release.

.PARAMETER RuntimeIdentifier
    Target RID. Default: win-x64.

.PARAMETER Framework
    Target framework moniker. Default: net11.0.

.PARAMETER OutputPath
    Disposable output directory. Default: a unique folder under %TEMP%.

.PARAMETER ManifestPath
    Output path for the JSON digest and prerequisite manifest. Default: <OutputPath>\publish-manifest.json.

.PARAMETER SkipStartupCheck
    Skip executing the published executable in disabled-route mode.

.PARAMETER CleanUp
    Delete OutputPath after completing publish, manifest recording, and startup check.
#>
[CmdletBinding()]
param(
    [string]$ProjectPath = 'src/Mailer.Feedback.Worker/Mailer.Feedback.Worker.csproj',
    [string]$Configuration = 'Release',
    [string]$RuntimeIdentifier = 'win-x64',
    [string]$Framework = 'net11.0',
    [string]$OutputPath = '',
    [string]$ManifestPath = '',
    [switch]$SkipStartupCheck,
    [switch]$CleanUp
)

$ErrorActionPreference = 'Stop'

$serviceRoot = Split-Path -Parent $PSScriptRoot
$resolvedProject = if ([System.IO.Path]::IsPathRooted($ProjectPath)) {
    $ProjectPath
} else {
    Join-Path $serviceRoot $ProjectPath
}

if (-not (Test-Path -LiteralPath $resolvedProject)) {
    throw "Project file not found: $resolvedProject"
}

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $env:TEMP ('mailer-feedback-worker-publish-{0}' -f (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
}

if ([string]::IsNullOrWhiteSpace($ManifestPath)) {
    $ManifestPath = Join-Path $OutputPath 'publish-manifest.json'
}

if (Test-Path -LiteralPath $OutputPath) {
    Remove-Item -LiteralPath $OutputPath -Recurse -Force
}
New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null

$startupWorkingDir = Join-Path $env:TEMP ('mailer-feedback-worker-rehearsal-{0}' -f (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))

try {
    $publishArgs = @(
        'publish', $resolvedProject,
        '--configuration', $Configuration,
        '--runtime', $RuntimeIdentifier,
        '--framework', $Framework,
        '--self-contained', 'false',
        '--output', $OutputPath
    )

    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    $exePath = Join-Path $OutputPath 'Mailer.Feedback.Worker.exe'
    $dllPath = Join-Path $OutputPath 'Mailer.Feedback.Worker.dll'
    $runtimeConfigPath = Join-Path $OutputPath 'Mailer.Feedback.Worker.runtimeconfig.json'

    foreach ($requiredFile in @($exePath, $dllPath, $runtimeConfigPath)) {
        if (-not (Test-Path -LiteralPath $requiredFile)) {
            throw "Expected published artifact missing: $requiredFile"
        }
    }

    $coreClrPath = Join-Path $OutputPath 'coreclr.dll'
    if (Test-Path -LiteralPath $coreClrPath) {
        throw "Expected framework-dependent publish output, but found bundled runtime file: $coreClrPath"
    }

    $runtimeConfig = Get-Content -LiteralPath $runtimeConfigPath -Raw | ConvertFrom-Json
    $frameworkNode = $runtimeConfig.runtimeOptions.framework
    if ($null -eq $frameworkNode) {
        throw "Missing runtimeOptions.framework in $runtimeConfigPath"
    }

    $exeHash = (Get-FileHash -LiteralPath $exePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $dllHash = (Get-FileHash -LiteralPath $dllPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $runtimeConfigHash = (Get-FileHash -LiteralPath $runtimeConfigPath -Algorithm SHA256).Hash.ToLowerInvariant()

    $exeInfo = Get-Item -LiteralPath $exePath
    $dllInfo = Get-Item -LiteralPath $dllPath

    $installedNet11Runtimes = @(& dotnet --list-runtimes 2>$null | Where-Object { $_ -match '^Microsoft\.NETCore\.App\s+11\.' })

    $startupExecuted = $false
    $startupExitCode = $null
    $startupStdout = ''
    $startupStderr = ''

    if (-not $SkipStartupCheck) {
        New-Item -ItemType Directory -Path $startupWorkingDir -Force | Out-Null

        $psi = [System.Diagnostics.ProcessStartInfo]::new()
        $psi.FileName = $exePath
        $psi.WorkingDirectory = $startupWorkingDir
        $psi.UseShellExecute = $false
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.CreateNoWindow = $true

        $rehearsalEnv = @{
            'Mailer__Feedback__RuntimeMode'              = 'Local'
            'Mailer__Feedback__LiveProviderRouteEnabled' = 'false'
            'Mailer__Feedback__Region'                   = 'ap-south-1'
            'Mailer__Feedback__QueueUrl'                 = 'https://sqs.ap-south-1.amazonaws.com/123456789012/visionscan-ses-feedback'
            'Mailer__Feedback__TopicArn'                 = 'arn:aws:sns:ap-south-1:123456789012:visionscan-ses-events'
            'Mailer__Feedback__ConfigurationSet'         = 'visionscan-transactional'
            'Mailer__Feedback__TenantId'                 = 'acme'
            'Mailer__Feedback__AppId'                    = 'billing'
            'Mailer__Feedback__StreamId'                 = 'transactional'
            'Mailer__Feedback__RouteVersionId'           = 'route-ses-feedback-v1'
            'Mailer__Feedback__HandoffNamespace'         = 'mailer:handoff:ses'
            'Mailer__Feedback__CallbackNamespace'        = 'mailer:callback:ses'
            'Mailer__Feedback__ConnectionString'         = 'Host=127.0.0.1;Port=1;Database=mailer_disabled_rehearsal;Username=mailer;Password=not-used;SslMode=Disable'
        }

        foreach ($pair in $rehearsalEnv.GetEnumerator()) {
            $psi.Environment[$pair.Key] = $pair.Value
        }

        $process = [System.Diagnostics.Process]::Start($psi)
        $startupStdout = $process.StandardOutput.ReadToEnd().Trim()
        $startupStderr = $process.StandardError.ReadToEnd().Trim()
        if (-not $process.WaitForExit(30000)) {
            $process.Kill($true)
            throw 'Disabled startup rehearsal timed out after 30 seconds.'
        }

        $startupExecuted = $true
        $startupExitCode = $process.ExitCode
        if ($startupExitCode -ne 0) {
            throw "Disabled startup rehearsal failed with exit code $startupExitCode. Stderr: $startupStderr"
        }

        if ($startupStdout -notmatch 'live provider route is disabled at release\. Halting safely before creating AWS clients\.') {
            throw "Unexpected disabled startup output: $startupStdout"
        }
    }

    $manifest = [ordered]@{
        story                = 'MLR-0272'
        publishedAtUtc       = (Get-Date).ToUniversalTime().ToString('O')
        project              = $ProjectPath
        configuration        = $Configuration
        framework            = $Framework
        runtimeIdentifier    = $RuntimeIdentifier
        deploymentMode       = 'framework-dependent'
        selfContained        = $false
        runtimePrerequisite  = [ordered]@{
            tfm                   = [string]$runtimeConfig.runtimeOptions.tfm
            frameworkName         = [string]$frameworkNode.name
            frameworkVersion      = [string]$frameworkNode.version
            installedNet11Runtime = $installedNet11Runtimes
            minimumHostNote       = 'Requires .NET 11 Runtime (Microsoft.NETCore.App 11.x) on win-x64.'
        }
        artifacts            = [ordered]@{
            outputPath          = $OutputPath
            exePath             = $exePath
            exeSha256           = $exeHash
            exeBytes            = $exeInfo.Length
            dllPath             = $dllPath
            dllSha256           = $dllHash
            dllBytes            = $dllInfo.Length
            runtimeConfigPath   = $runtimeConfigPath
            runtimeConfigSha256 = $runtimeConfigHash
        }
        disabledStartupCheck = [ordered]@{
            executed                 = $startupExecuted
            exitCode                 = $startupExitCode
            stdout                   = $startupStdout
            stderr                   = $startupStderr
            liveProviderRouteEnabled = $false
            windowsServiceRegistered = $false
        }
    }

    $manifestDir = Split-Path -Parent $ManifestPath
    if (-not (Test-Path -LiteralPath $manifestDir)) {
        New-Item -ItemType Directory -Path $manifestDir -Force | Out-Null
    }

    $manifestJson = $manifest | ConvertTo-Json -Depth 6
    Set-Content -LiteralPath $ManifestPath -Value $manifestJson -Encoding UTF8

    Write-Host "Published framework-dependent $RuntimeIdentifier ($Framework) worker to $OutputPath"
    Write-Host "EXE SHA-256: $exeHash"
    Write-Host "DLL SHA-256: $dllHash"
    Write-Host "Runtime prerequisite: $($frameworkNode.name) $($frameworkNode.version) ($($runtimeConfig.runtimeOptions.tfm))"
    Write-Host "Manifest: $ManifestPath"
}
finally {
    if (Test-Path -LiteralPath $startupWorkingDir) {
        Remove-Item -LiteralPath $startupWorkingDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($CleanUp -and (Test-Path -LiteralPath $OutputPath)) {
        Remove-Item -LiteralPath $OutputPath -Recurse -Force -ErrorAction SilentlyContinue
    }
}
