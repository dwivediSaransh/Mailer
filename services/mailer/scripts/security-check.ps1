<#
.SYNOPSIS
    Mailer local dependency, license, SBOM and secret scan gate (MLR-0019).

.DESCRIPTION
    Runs local, read-only checks over the Mailer solution and records the exact
    commands, output and exit codes:

      1. SDK/version preflight against global.json (approved SDK 11.0.101)
      2. Dependency inventory (dotnet list package --include-transitive)
      3. NuGet audit vulnerability scan (dotnet list package --vulnerable)
      4. License metadata scan against an explicit allowlist, using the local
         NuGet cache nuspecs (no package download, no external database)
      5. CycloneDX 1.6 SBOM generation from obj/project.assets.json
      6. Secret scan of tracked git files with redacted findings (the matched
         value is never printed)

    Optional -RunTests executes the focused xUnit test project and propagates a
    non-zero test exit into the gate result.

    External SBOM/secret scanners (syft, trivy, grype, osv-scanner) are not
    installed in this environment and are not invoked. The native checks above
    are the gate; their results are not replaced by tool presence.

    The script never modifies project files, the ledger, or any other module.
    Logs and the SBOM default to %TEMP%; pass -LogPath/-SbomPath to keep them.

.PARAMETER Solution
    Solution to scan. Default: Mailer.sln relative to services/mailer.

.PARAMETER TestProject
    Test project for -RunTests. Default: tests/Mailer.Tests/Mailer.Tests.csproj.

.PARAMETER TestFilter
    xUnit filter for -RunTests. Default: FullyQualifiedName~SmokeTests.

.PARAMETER LogPath
    Transcript path. Default: timestamped file under %TEMP%.

.PARAMETER SbomPath
    CycloneDX JSON output path. Default: timestamped file under %TEMP%.

.PARAMETER RunTests
    Also run the focused test project and propagate its exit code.

.PARAMETER StrictLicense
    Treat packages without machine-readable license metadata as a violation.

.NOTES
    Exit codes:
      0 gate passed (no policy violations; recorded gaps listed)
      1 policy violation (secret, disallowed license, vulnerable package, SDK
         mismatch when treated as policy, or failed optional test)
      2 precondition/tooling failure (missing dotnet/solution/git, unreadable
         assets, SBOM write/parse failure) - fail closed
      3 internal error
#>
[CmdletBinding()]
param(
    [string]$Solution = 'Mailer.sln',
    [string]$TestProject = 'tests/Mailer.Tests/Mailer.Tests.csproj',
    [string]$TestFilter = 'FullyQualifiedName~SmokeTests',
    [string]$LogPath = '',
    [string]$SbomPath = '',
    [string]$RepositoryRoot = '',
    [switch]$RunTests,
    [switch]$StrictLicense
)

$ErrorActionPreference = 'Stop'

$script:LastExitCode = 0
$script:LastOutput = ''

function Write-Log {
    param([string]$Message, [string]$Level = 'INFO')
    $line = '{0} [{1}] {2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Level, $Message
    Write-Host $line
    if ($null -ne $LogPath) {
        Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8
    }
}

function Stop-Gate {
    param([string]$Message, [int]$ExitCode)
    Write-Log $Message 'ERROR'
    Write-Log ('GATE FAILED (exit {0})' -f $ExitCode) 'ERROR'
    exit $ExitCode
}

function Invoke-Recorded {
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
        $script:LastExitCode = $LASTEXITCODE
    } catch {
        $script:LastExitCode = 127
        $output = @("Unable to execute '$($CommandLine[0])': " + $_.Exception.Message)
    } finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }
    $lines = @()
    foreach ($item in @($output)) {
        if ($null -ne $item) {
            $text = $item.ToString()
            $lines += $text
            Write-Host $text
            Add-Content -LiteralPath $LogPath -Value $text -Encoding UTF8
        }
    }
    $script:LastOutput = $lines -join [Environment]::NewLine
    Write-Log ('EXIT: {0}' -f $script:LastExitCode)
    return $script:LastExitCode
}

function ConvertFrom-LicenseUrl {
    param([string]$Url)
    if ($Url -match 'licenses\.nuget\.org/(?<id>[^/?#]+)') {
        return $Matches['id']
    }
    return $null
}

function Get-PackageLicense {
    param([string]$Id, [string]$Version)
    $cacheRoot = $env:NUGET_PACKAGES
    if ([string]::IsNullOrWhiteSpace($cacheRoot)) {
        $cacheRoot = Join-Path $env:USERPROFILE '.nuget\packages'
    }
    $safeId = $Id.ToLowerInvariant()
    $nuspec = Join-Path (Join-Path (Join-Path $cacheRoot $safeId) $Version) ($safeId + '.nuspec')
    if (-not (Test-Path -LiteralPath $nuspec)) {
        return $null
    }
    try {
        $xml = New-Object System.Xml.XmlDocument
        $xml.Load($nuspec)
        $licenseNode = $xml.SelectSingleNode("//*[local-name()='license']")
        if ($null -ne $licenseNode -and -not [string]::IsNullOrWhiteSpace($licenseNode.InnerText)) {
            return $licenseNode.InnerText.Trim()
        }
        $urlNode = $xml.SelectSingleNode("//*[local-name()='licenseUrl']")
        if ($null -ne $urlNode -and -not [string]::IsNullOrWhiteSpace($urlNode.InnerText)) {
            return ConvertFrom-LicenseUrl -Url $urlNode.InnerText.Trim()
        }
    } catch {
        return $null
    }
    return $null
}

function Test-LicenseAllowed {
    param([string]$License)
    if ([string]::IsNullOrWhiteSpace($License)) {
        return $false
    }
    $expression = $License.Trim()
    if ($script:AllowedLicenses -contains $expression) {
        return $true
    }
    if ($expression -match '\sOR\s') {
        $alternatives = $expression -split '\sOR\s'
        foreach ($alternative in $alternatives) {
            if ($script:AllowedLicenses -contains $alternative.Trim()) {
                return $true
            }
        }
        return $false
    }
    # License exceptions (WITH) and compound expressions (AND) are not allowed
    # unless the exact expression is allowlisted.
    return $false
}

function Test-IsBinary {
    param([string]$Path)
    try {
        $bytes = [System.IO.File]::ReadAllBytes($Path)
        $sample = [Math]::Min($bytes.Length, 8000)
        for ($i = 0; $i -lt $sample; $i++) {
            if ($bytes[$i] -eq 0) {
                return $true
            }
        }
        return $false
    } catch {
        return $true
    }
}

# ---------------------------------------------------------------------------
# Preflight
# ---------------------------------------------------------------------------
$root = Split-Path -Parent $PSScriptRoot
$repositoryRootExplicit = -not [string]::IsNullOrWhiteSpace($RepositoryRoot)
if (-not $repositoryRootExplicit) {
    $RepositoryRoot = $root
}
if (-not (Test-Path -LiteralPath $RepositoryRoot)) {
    Stop-Gate ('Repository root not found: ' + $RepositoryRoot) 2
}
if ([string]::IsNullOrWhiteSpace($LogPath)) {
    $LogPath = Join-Path $env:TEMP ('mailer-security-{0}.log' -f (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
}
if ([string]::IsNullOrWhiteSpace($SbomPath)) {
    $SbomPath = Join-Path $env:TEMP ('mailer-sbom-{0}.json' -f (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
}

$script:AllowedLicenses = @(
    'MIT',
    'Apache-2.0',
    'BSD-2-Clause',
    'BSD-3-Clause',
    'ISC',
    'MS-PL',
    'MIT-0',
    'Unlicense',
    'CC0-1.0'
)

$failures = New-Object System.Collections.Generic.List[string]
$unverifiedLicenses = New-Object System.Collections.Generic.List[string]
$packages = New-Object System.Collections.Generic.List[object]

Write-Log 'MLR-0019 local dependency, license, SBOM and secret scan gate'
Write-Log ('repo root: ' + $root)
Write-Log ('log: ' + $LogPath)
Write-Log ('sbom: ' + $SbomPath)

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($null -eq $dotnet) {
    Stop-Gate 'dotnet CLI not found in PATH. Use the approved .NET SDK 11.0.101 and re-run.' 2
}

$globalJsonPath = Join-Path $root 'global.json'
if (-not (Test-Path -LiteralPath $globalJsonPath)) {
    Stop-Gate ('global.json not found at ' + $globalJsonPath + '.') 2
}
$globalJson = Get-Content -LiteralPath $globalJsonPath -Raw | ConvertFrom-Json
$requiredSdk = [string]$globalJson.sdk.version

$versionOutput = & dotnet --version 2>&1
$installedSdk = ''
foreach ($line in @($versionOutput)) {
    $candidate = ([string]$line).Trim()
    if ($candidate -match '^\d+\.\d+\.\d+') {
        $installedSdk = $candidate
        break
    }
}
if ([string]::IsNullOrWhiteSpace($installedSdk)) {
    Stop-Gate ('dotnet --version did not report an SDK version: ' + (($versionOutput | Out-String).Trim())) 2
}
if ($installedSdk -ne $requiredSdk) {
    Stop-Gate ('Installed SDK {0} does not match global.json {1}. Use the approved SDK 11.0.101.' -f $installedSdk, $requiredSdk) 2
}
Write-Log ('dotnet SDK: ' + $installedSdk)

$solutionPath = $Solution
if (-not [IO.Path]::IsPathRooted($solutionPath)) {
    $solutionPath = Join-Path $root $Solution
}
if (-not (Test-Path -LiteralPath $solutionPath)) {
    Stop-Gate ('Solution not found: ' + $solutionPath) 2
}

$gitExe = 'C:/Program Files/Git/cmd/git.exe'
if (-not (Test-Path -LiteralPath $gitExe)) {
    $gitExe = 'git'
}

$gitCode = Invoke-Recorded 'git repository root check' @($gitExe, '-C', $root, 'rev-parse', '--show-toplevel')
if ($gitCode -ne 0) {
    Stop-Gate 'Not inside a Git work tree; secret scanning requires tracked files.' 2
}
$gitTopLevel = ''
foreach ($line in @($script:LastOutput -split "`r?`n")) {
    if (-not [string]::IsNullOrWhiteSpace($line)) {
        $gitTopLevel = $line.Trim()
        break
    }
}
if ([string]::IsNullOrWhiteSpace($gitTopLevel)) {
    Stop-Gate 'Could not determine the Git work tree root.' 2
}
if (-not $repositoryRootExplicit) {
    $RepositoryRoot = $gitTopLevel
}
Write-Log ('secret scan root: ' + $RepositoryRoot)

# ---------------------------------------------------------------------------
# 1/5: dependency inventory
# ---------------------------------------------------------------------------
$inventoryCode = Invoke-Recorded 'dependency inventory' @(
    'dotnet', 'list', $solutionPath, 'package', '--include-transitive'
)
if ($inventoryCode -ne 0) {
    Stop-Gate ('Dependency inventory failed with exit code {0}.' -f $inventoryCode) 2
}
if ([string]::IsNullOrWhiteSpace($script:LastOutput)) {
    Stop-Gate 'Dependency inventory produced no output.' 2
}
if ($script:LastOutput -match 'Unable to find a project to restore|does not contain any projects|No projects are available') {
    Stop-Gate 'The solution does not contain any restorable projects; refusing to report a pass.' 2
}

# ---------------------------------------------------------------------------
# 2/5: NuGet vulnerability audit
# ---------------------------------------------------------------------------
$vulnCode = Invoke-Recorded 'NuGet vulnerability audit' @(
    'dotnet', 'list', $solutionPath, 'package', '--vulnerable', '--include-transitive'
)
if ($vulnCode -ne 0) {
    $failures.Add(('Vulnerability audit command failed with exit code {0}.' -f $vulnCode))
} elseif ($script:LastOutput -match 'has the following vulnerable packages|NU1901|NU1902|NU1903') {
    $failures.Add('NuGet audit reports vulnerable package(s) or advisories.')
    Write-Log 'Vulnerable packages or advisories detected (see audit output above).' 'ERROR'
} else {
    Write-Log 'No vulnerable packages or advisories reported by NuGet audit.'
}

# ---------------------------------------------------------------------------
# 3/5: license metadata from local NuGet cache nuspecs
# ---------------------------------------------------------------------------
$slnList = & dotnet sln $solutionPath list 2>&1
$slnExit = $LASTEXITCODE
if ($slnExit -ne 0) {
    Stop-Gate ('dotnet sln list failed with exit code {0}.' -f $slnExit) 2
}
$projects = @($slnList | Where-Object { $_ -match '\.csproj\s*$' } | ForEach-Object { $_.Trim() })
if ($projects.Count -eq 0) {
    Stop-Gate 'No projects found in the solution; cannot resolve packages.' 2
}

$seenPackages = New-Object 'System.Collections.Generic.HashSet[string]'
$licenseAllowed = 0
$licenseUnverified = 0
$licenseDisallowed = 0

foreach ($project in $projects) {
    $projectFull = $project
    if (-not [IO.Path]::IsPathRooted($projectFull)) {
        $projectFull = Join-Path $root $projectFull
    }
    $assetsPath = Join-Path (Split-Path -Parent $projectFull) 'obj/project.assets.json'
    if (-not (Test-Path -LiteralPath $assetsPath)) {
        $unverifiedLicenses.Add(('missing assets file: ' + $projectFull))
        Write-Log ('LICENSE UNVERIFIED missing assets file for ' + $projectFull) 'WARN'
        continue
    }
    try {
        $assets = Get-Content -LiteralPath $assetsPath -Raw | ConvertFrom-Json
    } catch {
        $unverifiedLicenses.Add(('unreadable assets file: ' + $assetsPath))
        Write-Log ('LICENSE UNVERIFIED unreadable assets file ' + $assetsPath) 'WARN'
        continue
    }
    foreach ($property in $assets.libraries.PSObject.Properties) {
        $library = $property.Value
        if ($null -eq $library -or $library.type -ne 'package') {
            continue
        }
        $parts = $property.Name -split '/'
        if ($parts.Count -lt 2) {
            continue
        }
        $packageId = $parts[0]
        $packageVersion = $parts[1]
        $packageKey = ('{0}@{1}' -f $packageId, $packageVersion).ToLowerInvariant()
        if (-not $seenPackages.Add($packageKey)) {
            continue
        }
        $license = Get-PackageLicense -Id $packageId -Version $packageVersion
        $packages.Add([PSCustomObject]@{
            Id = $packageId
            Version = $packageVersion
            License = $license
        })
        if ([string]::IsNullOrWhiteSpace($license)) {
            $licenseUnverified++
            $unverifiedLicenses.Add(('{0} {1}' -f $packageId, $packageVersion))
            Write-Log ('LICENSE UNVERIFIED {0} {1}' -f $packageId, $packageVersion) 'WARN'
        } elseif (Test-LicenseAllowed -License $license) {
            $licenseAllowed++
        } else {
            $licenseDisallowed++
            $failures.Add(('License not allowed: {0} {1} ({2})' -f $packageId, $packageVersion, $license))
            Write-Log ('LICENSE DISALLOWED {0} {1} ({2})' -f $packageId, $packageVersion, $license) 'ERROR'
        }
    }
}

Write-Log ('LICENSE summary: allowed={0} unverified={1} disallowed={2} distinct packages={3}' -f `
    $licenseAllowed, $licenseUnverified, $licenseDisallowed, $packages.Count)
if ($StrictLicense -and $licenseUnverified -gt 0) {
    $failures.Add(('Strict license mode: {0} package(s) without machine-readable license metadata.' -f $licenseUnverified))
}

# ---------------------------------------------------------------------------
# 4/5: CycloneDX 1.6 SBOM
# ---------------------------------------------------------------------------
$components = @()
foreach ($package in $packages) {
    $component = [PSCustomObject]@{
        type = 'library'
        'bom-ref' = ('pkg:nuget/{0}@{1}' -f $package.Id, $package.Version)
        name = $package.Id
        version = $package.Version
    }
    if (-not [string]::IsNullOrWhiteSpace($package.License)) {
        $component | Add-Member -NotePropertyName licenses -NotePropertyValue @(
            [PSCustomObject]@{
                license = [PSCustomObject]@{ id = $package.License }
            }
        )
    }
    $components += $component
}

$sbom = [PSCustomObject]@{
    bomFormat = 'CycloneDX'
    specVersion = '1.6'
    metadata = [PSCustomObject]@{
        component = [PSCustomObject]@{
            type = 'application'
            'bom-ref' = 'pkg:local/mailer@local'
            name = 'Mailer'
            version = 'local'
        }
        tools = [PSCustomObject]@{
            components = @(
                [PSCustomObject]@{
                    type = 'application'
                    name = 'security-check.ps1'
                    version = '1.0.0'
                }
            )
        }
    }
    components = $components
}

try {
    $sbomDirectory = Split-Path -Parent $SbomPath
    if ($sbomDirectory -and -not (Test-Path -LiteralPath $sbomDirectory)) {
        New-Item -ItemType Directory -Path $sbomDirectory -Force | Out-Null
    }
    $sbomJson = $sbom | ConvertTo-Json -Depth 12
    Set-Content -LiteralPath $SbomPath -Value $sbomJson -Encoding UTF8
    $roundTrip = Get-Content -LiteralPath $SbomPath -Raw | ConvertFrom-Json
    if ($null -eq $roundTrip.components -or @($roundTrip.components).Count -ne $packages.Count) {
        Stop-Gate ('SBOM round-trip component count mismatch ({0} vs {1}).' -f @($roundTrip.components).Count, $packages.Count) 2
    }
    Write-Log ('SBOM written and validated: ' + $SbomPath + ' (' + $packages.Count + ' components)')
} catch {
    Stop-Gate ('SBOM generation/validation failed: ' + $_.Exception.Message) 2
}

# ---------------------------------------------------------------------------
# 5/5: secret scan of tracked files (redacted findings only)
# ---------------------------------------------------------------------------
$secretPatterns = @(
    @{ Name = 'AWS access key ID'; Expression = '\b(?:AKIA|ASIA|AIDA|AROA)[A-Z0-9]{16}\b' },
    @{ Name = 'Private key block'; Expression = '-----BEGIN (?:RSA |EC |DSA |OPENSSH |PGP )?PRIVATE KEY-----' },
    @{ Name = 'GitHub token'; Expression = '\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{36,}\b|\bgithub_pat_[A-Za-z0-9_]{22,}\b' },
    @{ Name = 'Slack token'; Expression = '\bxox[abposr]-[A-Za-z0-9-]{10,}\b' },
    @{ Name = 'Google API key'; Expression = '\bAIza[0-9A-Za-z_-]{35}\b' },
    @{ Name = 'Stripe live secret'; Expression = '\bsk_live_[0-9A-Za-z]{24,}\b' }
)
# .env.example is a documented local fixture with a non-production placeholder;
# the real .env is gitignored. Tracked fixtures may contain such placeholders.
$secretAllowPatterns = @(
    '^\.env\.example$'
)

$tracked = & $gitExe -C $RepositoryRoot ls-files 2>&1
$trackedExit = $LASTEXITCODE
if ($trackedExit -ne 0) {
    Stop-Gate ('git ls-files failed with exit code {0}.' -f $trackedExit) 2
}

$secretFindings = 0
$scannedFiles = 0
foreach ($path in @($tracked)) {
    $relative = ([string]$path).Trim()
    if ([string]::IsNullOrWhiteSpace($relative)) {
        continue
    }
    $allowed = $false
    foreach ($pattern in $secretAllowPatterns) {
        if ($relative -match $pattern) {
            $allowed = $true
            break
        }
    }
    if ($allowed) {
        continue
    }
    $fullPath = Join-Path $RepositoryRoot $relative
    if (-not (Test-Path -LiteralPath $fullPath)) {
        continue
    }
    $item = Get-Item -LiteralPath $fullPath
    if (-not $item.PSIsContainer) {
        if ($item.Length -gt 2MB) {
            Write-Log ('SECRET SCAN skipped oversized file: ' + $relative) 'WARN'
            continue
        }
        if (Test-IsBinary -Path $fullPath) {
            continue
        }
        $scannedFiles++
        foreach ($rule in $secretPatterns) {
            $hits = Select-String -LiteralPath $fullPath -Pattern $rule.Expression -AllMatches -ErrorAction SilentlyContinue
            if ($null -eq $hits) {
                continue
            }
            foreach ($hit in @($hits)) {
                $secretFindings++
                # Never write the matched value: path:line and rule only.
                Write-Log ('SECRET {0}:{1}:{2}' -f $relative, $hit.LineNumber, $rule.Name) 'ERROR'
                $failures.Add(('Potential secret in {0}:{1} ({2}).' -f $relative, $hit.LineNumber, $rule.Name))
            }
        }
    }
}

Write-Log ('SECRET summary: files={0} findings={1}' -f $scannedFiles, $secretFindings)

# ---------------------------------------------------------------------------
# Optional focused test (failure propagation)
# ---------------------------------------------------------------------------
if ($RunTests) {
    $testProjectPath = $TestProject
    if (-not [IO.Path]::IsPathRooted($testProjectPath)) {
        $testProjectPath = Join-Path $root $testProjectPath
    }
    if (-not (Test-Path -LiteralPath $testProjectPath)) {
        $failures.Add('Test project not found: ' + $testProjectPath)
    } else {
        $testCode = Invoke-Recorded 'focused tests' @(
            'dotnet', 'test', $testProjectPath, '--nologo', '--filter', $TestFilter
        )
        if ($testCode -ne 0) {
            $failures.Add(('Focused test failed with exit code {0}.' -f $testCode))
        } elseif ($script:LastOutput -match 'No test matches the given testcase filter') {
            $failures.Add('Focused test filter matched no tests; refusing to report a pass.')
        }
    }
}

# ---------------------------------------------------------------------------
# Summary
# ---------------------------------------------------------------------------
Write-Log ''

if ($failures.Count -gt 0) {
    Write-Log ('GATE FAILED: {0} violation(s).' -f $failures.Count) 'ERROR'
    foreach ($failure in $failures) {
        Write-Log (' - ' + $failure) 'ERROR'
    }
    Write-Log ('log: ' + $LogPath) 'ERROR'
    exit 1
}

Write-Log 'GATE PASSED: SDK, dependency inventory, NuGet audit, license metadata, SBOM and secret scan completed.'
if ($licenseUnverified -gt 0) {
    Write-Log ('License metadata UNVERIFIED for {0} package(s); use -StrictLicense to fail on these.' -f $licenseUnverified) 'WARN'
}
Write-Log ('log: ' + $LogPath)
Write-Log ('sbom: ' + $SbomPath)
exit 0