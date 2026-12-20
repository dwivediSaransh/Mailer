<#
.SYNOPSIS
    Mailer local build and test gate (MLR-0018).

.DESCRIPTION
    Runs the local build/test gate in a fixed order: restore (solution and test
    project), solution build (no restore), test project build (no restore),
    focused test run (no build). Each step prints the exact command, its actual
    output and its exit code; a failed step stops the gate with a distinct
    non-zero exit code and is recorded in the log. The test project is built
    explicitly because the solution build does not produce its assembly.

    Restore uses only the local NuGet package cache and the NuGet sources
    already configured for this repository (repo-level NuGet.config or the
    user-level default). The script never adds feeds, downloads ad-hoc
    packages, installs tools, starts Docker, or contacts delivery providers.

    Scope: services/mailer/scripts/verify.ps1. It does not modify project
    files, the ledger, or any other module.

.PARAMETER Solution
    Solution to restore and build. Default: Mailer.sln, resolved relative to
    the services/mailer repository root (the parent of this script).

.PARAMETER TestProject
    Test project to run. Default: tests/Mailer.Tests/Mailer.Tests.csproj.

.PARAMETER TestFilter
    xUnit test filter. Default: FullyQualifiedName~SmokeTests.

.PARAMETER LogPath
    Log file to append the full transcript to. Default: a timestamped file
    under %TEMP%.

.EXAMPLE
    .\scripts\verify.ps1

.EXAMPLE
    .\scripts\verify.ps1 -LogPath C:\temp\mlr-0018-verify.log

.NOTES
    Exit codes: 0 passed; 1 preflight/configuration error; 2 restore failed;
    3 build failed; 4 test failed.
#>
[CmdletBinding()]
param(
    [string]$Solution = 'Mailer.sln',
    [string]$TestProject = 'tests/Mailer.Tests/Mailer.Tests.csproj',
    [string]$TestFilter = 'FullyQualifiedName~SmokeTests',
    [string]$LogPath = ''
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($LogPath)) {
    $LogPath = Join-Path $env:TEMP ('mailer-verify-{0}.log' -f (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
}

function Write-Log {
    param([string]$Message, [string]$Level = 'INFO')
    $line = '{0} [{1}] {2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Level, $Message
    Write-Host $line
    Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8
}

function Stop-Gate {
    param([string]$Message, [int]$ExitCode)
    Write-Log $Message 'ERROR'
    Write-Log ('GATE FAILED (exit {0})' -f $ExitCode)
    exit $ExitCode
}

function Invoke-Step {
    param(
        [string]$Name,
        [string[]]$CommandLine
    )
    Write-Log ''
    Write-Log "== $Name =="
    Write-Log ('COMMAND: ' + ($CommandLine -join ' '))
    $previousErrorActionPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $CommandLine[0] @($CommandLine[1..($CommandLine.Length - 1)]) 2>&1
        $exitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }
    foreach ($line in @($output)) {
        if ($null -ne $line) {
            $text = $line.ToString()
            Write-Host $text
            Add-Content -LiteralPath $LogPath -Value $text -Encoding UTF8
        }
    }
    Write-Log ('EXIT: {0}' -f $exitCode)
    return $exitCode
}

Write-Log 'MLR-0018 local build and test gate'
Write-Log ('repo root: ' + $repoRoot)
Write-Log ('log: ' + $LogPath)

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($null -eq $dotnet) {
    Stop-Gate 'dotnet CLI not found in PATH. Install/use the approved .NET SDK and re-run.' 1
}

$globalJsonPath = Join-Path $repoRoot 'global.json'
if (-not (Test-Path -LiteralPath $globalJsonPath)) {
    Stop-Gate ('global.json not found at ' + $globalJsonPath + '.') 1
}
$globalJson = Get-Content -LiteralPath $globalJsonPath -Raw | ConvertFrom-Json
$requiredSdk = [string]$globalJson.sdk.version

$versionOutput = & dotnet --version 2>&1
if ($LASTEXITCODE -ne 0) {
    Stop-Gate ('dotnet --version failed (exit {0}): {1}' -f $LASTEXITCODE, (($versionOutput | Out-String).Trim())) 1
}
$installedSdk = (@($versionOutput) | Where-Object { $null -ne $_ -and $_.ToString().Trim() } | Select-Object -First 1).ToString().Trim()
if ($installedSdk -ne $requiredSdk) {
    Stop-Gate ('Installed SDK {0} does not match global.json {1}. Use the approved SDK 11.0.101.' -f $installedSdk, $requiredSdk) 1
}
Write-Log ('dotnet: ' + $installedSdk)

if (-not [IO.Path]::IsPathRooted($Solution)) {
    $SolutionPath = Join-Path $repoRoot $Solution
} else {
    $SolutionPath = $Solution
}
if (-not [IO.Path]::IsPathRooted($TestProject)) {
    $TestProjectPath = Join-Path $repoRoot $TestProject
} else {
    $TestProjectPath = $TestProject
}
if (-not (Test-Path -LiteralPath $SolutionPath)) {
    Stop-Gate ('Solution not found: ' + $SolutionPath) 1
}
if (-not (Test-Path -LiteralPath $TestProjectPath)) {
    Stop-Gate ('Test project not found: ' + $TestProjectPath) 1
}

$slnList = & dotnet sln $SolutionPath list 2>&1
$slnExit = $LASTEXITCODE
if ($slnExit -ne 0) {
    foreach ($line in @($slnList)) {
        if ($null -ne $line) { Write-Host $line.ToString(); Add-Content -LiteralPath $LogPath -Value $line.ToString() -Encoding UTF8 }
    }
    Stop-Gate ('dotnet sln list failed (exit {0}).' -f $slnExit) 1
}
$slnText = ($slnList | Out-String)
if ($slnText -notmatch [regex]::Escape((Split-Path -Leaf $TestProjectPath))) {
    Stop-Gate ('The test project {0} is not part of {1}.' -f (Split-Path -Leaf $TestProjectPath), (Split-Path -Leaf $SolutionPath)) 1
}

Write-Log ''
Write-Log 'STEP 1/4: restore'
$restoreCode = Invoke-Step -Name 'restore solution' -CommandLine @('dotnet', 'restore', $SolutionPath, '--nologo')
if ($restoreCode -ne 0) {
    Stop-Gate ('Restore failed with exit code {0}. The gate stopped before build/test.' -f $restoreCode) 2
}
$testRestoreCode = Invoke-Step -Name 'restore test project' -CommandLine @('dotnet', 'restore', $TestProjectPath, '--nologo')
if ($testRestoreCode -ne 0) {
    Stop-Gate ('Test project restore failed with exit code {0}. The gate stopped before build/test.' -f $testRestoreCode) 2
}

Write-Log ''
Write-Log 'STEP 2/4: build solution'
$buildCode = Invoke-Step -Name 'build solution' -CommandLine @('dotnet', 'build', $SolutionPath, '--no-restore', '--nologo')
if ($buildCode -ne 0) {
    Stop-Gate ('Build failed with exit code {0}. The gate stopped before test.' -f $buildCode) 3
}

Write-Log ''
Write-Log 'STEP 3/4: build test project'
$testBuildCode = Invoke-Step -Name 'build test project' -CommandLine @('dotnet', 'build', $TestProjectPath, '--no-restore', '--nologo')
if ($testBuildCode -ne 0) {
    Stop-Gate ('Test project build failed with exit code {0}. The gate stopped before test.' -f $testBuildCode) 3
}

Write-Log ''
Write-Log 'STEP 4/4: test'
$testCode = Invoke-Step -Name 'test' -CommandLine @('dotnet', 'test', $TestProjectPath, '--no-build', '--nologo', '--filter', $TestFilter)
if ($testCode -ne 0) {
    Stop-Gate ('Test failed with exit code {0}.' -f $testCode) 4
}

Write-Log ''
Write-Log 'GATE PASSED: restore, solution build and focused tests succeeded.'
Write-Log ('log: ' + $LogPath)
exit 0