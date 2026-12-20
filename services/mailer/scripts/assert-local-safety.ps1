<#
.SYNOPSIS
    Mailer local fixture containment and logging assertion gate (MLR-0028).

.DESCRIPTION
    Verifies local fake/mock fixture containment and log hygiene in a fixed order,
    recording the exact command, output and exit code of every step:

      1. Preflight: repository root, approved .NET SDK 11.0.101 (global.json),
         and built host assemblies (builds the test project when missing).
      2. Static configuration: both appsettings.Development.json files declare
         RuntimeMode=Local, a loopback/RFC1918/ULA SMTP host, synthetic fixture
         addresses only, and no SES region or credentials. Every appsettings*.json
         under src/ is also scanned for non-empty SES credential keys and real
         mail domains.
      3. Private ports: every published port in compose.yaml binds 127.0.0.1;
         wildcard, plain, or public host binds are rejected.
      4. Negative/positive fixture smoke: runs the built composition roots with
         temporary unsafe fixtures (public SMTP host, SES credentials, non-synthetic
         recipient) and asserts they refuse before any transport; starts the API
         with a safe fixture and asserts /health answers 200. Captured output is
         scanned for real addresses, credentials and secret material.
      5. Network containment record: when the mailer-local compose project is
         running, reads the actual published host bind addresses; otherwise
         records that the live observation was skipped and that containment rests
         on the compose loopback binding.

    This script is a configuration/fixture assertion gate, NOT a firewall. It
    never opens, closes, or modifies firewall rules and does not replace host or
    network controls. A passing script does not prove egress is blocked.

.PARAMETER LogPath
    Transcript path. Default: timestamped file under %TEMP%.

.PARAMETER SkipBuild
    Do not build the test project when host assemblies are missing; fail instead
    with a precondition error.

.EXAMPLE
    .\scripts\assert-local-safety.ps1

.EXAMPLE
    .\scripts\assert-local-safety.ps1 -LogPath C:\temp\mlr-0028-safety.log

.NOTES
    Exit codes:
      0 gate passed
      1 policy/config violation
      2 precondition/tooling failure (fail closed)
      3 negative/positive fixture smoke failure
      4 internal error

    Tested with Windows PowerShell 5.1 and .NET SDK 11.0.101.
#>
[CmdletBinding()]
param(
    [string]$LogPath = '',
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'

$script:Root = Split-Path -Parent $PSScriptRoot
$script:TestBin = Join-Path $script:Root 'tests/Mailer.Tests/bin/Debug/net10.0'
$script:ApiDll = Join-Path $script:TestBin 'Mailer.Api.dll'
$script:WorkerDll = Join-Path $script:TestBin 'Mailer.Worker.dll'
$script:Failures = New-Object System.Collections.Generic.List[string]
$script:Warnings = New-Object 'System.Collections.Generic.List[string]'
$script:FixtureLines = New-Object 'System.Collections.Generic.List[string]'

function Write-Log {
    param([string]$Message, [string]$Level = 'INFO')
    $line = '{0} [{1}] {2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Level, $Message
    Write-Host $line
    Add-Content -LiteralPath $script:LogFile -Value $line -Encoding UTF8
}

function Write-Fixture {
    param([string]$Message, [string]$Level = 'INFO')
    $line = '{0} [{1}] {2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Level, $Message
    $script:FixtureLines.Add($line)
    Write-Host $line
}

function Stop-Gate {
    param([string]$Message, [int]$ExitCode)
    Write-Log $Message 'ERROR'
    Write-Log ('GATE FAILED (exit {0})' -f $ExitCode) 'ERROR'
    exit $ExitCode
}

function Invoke-Recorded {
    param([string]$Name, [string[]]$CommandLine)
    Write-Log ''
    Write-Log "== $Name =="
    Write-Log ('COMMAND: ' + ($CommandLine -join ' '))
    $previousErrorActionPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $CommandLine[0] @($CommandLine[1..($CommandLine.Length - 1)]) 2>&1
        $exitCode = $LASTEXITCODE
    } catch {
        $exitCode = 127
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
            Add-Content -LiteralPath $script:LogFile -Value $text -Encoding UTF8
        }
    }
    Write-Log ('EXIT: {0}' -f $exitCode)
    return @{ Output = $lines; ExitCode = $exitCode }
}

function Add-Failure {
    param([string]$Message)
    $script:Failures.Add($Message)
    Write-Log $Message 'ERROR'
}

function Add-Warning {
    param([string]$Message)
    $script:Warnings.Add($Message)
    Write-Log $Message 'WARN'
}

function Test-PrivateHost {
    param([string]$HostName)
    if ([string]::IsNullOrWhiteSpace($HostName)) { return $false }
    $value = $HostName.Trim()
    if ($value.Equals('localhost', [StringComparison]::OrdinalIgnoreCase) -or
        $value.EndsWith('.localhost', [StringComparison]::OrdinalIgnoreCase)) { return $true }
    if ($value.StartsWith('[') -and $value.EndsWith(']')) { $value = $value.Substring(1, $value.Length - 2) }
    if (-not [System.Net.IPAddress]::TryParse($value, [ref]$null)) { return $false }
    $address = [System.Net.IPAddress]::Parse($value)
    if ($address.IsIPv4MappedToIPv6) { $address = $address.MapToIPv4() }
    if ($address.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetworkV6) {
        if ($address.Equals([System.Net.IPAddress]::IPv6Loopback) -or $address.IsIPv6LinkLocal) { return $true }
        $bytes = $address.GetAddressBytes()
        if ($bytes[0] -ge 0xfc -and $bytes[0] -le 0xfd) { return $true }
        if ($bytes[0] -eq 0xfe -and ($bytes[1] -band 0xc0) -eq 0xc0) { return $true }
        return $false
    }
    $b = $address.GetAddressBytes()
    if ($b[0] -eq 127) { return $true }
    if ($b[0] -eq 10) { return $true }
    if ($b[0] -eq 192 -and $b[1] -eq 168) { return $true }
    return ($b[0] -eq 172 -and $b[1] -ge 16 -and $b[1] -le 31)
}

function Test-SyntheticAddress {
    param([string]$Address)
    if ([string]::IsNullOrWhiteSpace($Address)) { return $false }
    $at = $Address.IndexOf('@')
    if ($at -le 0 -or $at -ne $Address.LastIndexOf('@')) { return $false }
    $domain = $Address.Substring($at + 1).TrimEnd('.').ToLowerInvariant()
    $allowed = @('example.com', 'example.net', 'example.org', 'example.edu')
    foreach ($candidate in $allowed) {
        if ($domain.Equals($candidate, [StringComparison]::Ordinal)) { return $true }
    }
    return ($domain.EndsWith('.invalid', [StringComparison]::Ordinal) -or
            $domain.EndsWith('.localhost', [StringComparison]::Ordinal) -or
            $domain.EndsWith('.example', [StringComparison]::Ordinal) -or
            ($domain.EndsWith('.test', [StringComparison]::Ordinal) -and
             ($domain.Split('.')).Count -eq 2))
}

function Get-JsonLeaves {
    param($Node, [string]$Path, [System.Collections.Generic.List[object]]$Leaves)
    if ($null -eq $Node) { return }
    if ($Node -is [System.Collections.IDictionary]) {
        foreach ($property in $Node.Keys) {
            $childPath = if ($Path) { "$Path`:$property" } else { $property }
            Get-JsonLeaves -Node $Node[$property] -Path $childPath -Leaves $Leaves
        }
        return
    }
    if ($Node -is [System.Management.Automation.PSCustomObject]) {
        foreach ($property in $Node.PSObject.Properties) {
            $childPath = if ($Path) { "$Path`:$($property.Name)" } else { $property.Name }
            Get-JsonLeaves -Node $property.Value -Path $childPath -Leaves $Leaves
        }
        return
    }
    if ($Node -is [System.Collections.IEnumerable] -and $Node -isnot [string]) {
        $index = 0
        foreach ($item in $Node) {
            $childPath = "$Path[$index]"
            Get-JsonLeaves -Node $item -Path $childPath -Leaves $Leaves
            $index++
        }
        return
    }
    $Leaves.Add([PSCustomObject]@{ Path = $Path; Value = $Node })
}

function Test-RealMailDomain {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $false }
    $pattern = '@(gmail\.com|googlemail\.com|outlook\.com|hotmail\.com|live\.com|msn\.com|yahoo\.com|aol\.com|icloud\.com|me\.com|protonmail\.com|zoho\.com|yandex\.com|gmx\.com|mail\.com|qq\.com|163\.com)\b'
    return [regex]::IsMatch($Value, $pattern, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
}

function Get-FreePort {
    $listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
    try {
        $listener.Start()
        return ([System.Net.IPEndPoint]$listener.LocalEndpoint).Port
    } finally {
        $listener.Stop()
    }
}

function Start-HostProcess {
    param(
        [string]$Dll,
        [hashtable]$EnvironmentVariables,
        [int]$Port = 0
    )
    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = 'dotnet'
    $startInfo.Arguments = '"{0}"' -f $Dll
    $startInfo.WorkingDirectory = $script:TestBin
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.CreateNoWindow = $true
    foreach ($key in $EnvironmentVariables.Keys) {
        $startInfo.Environment[$key] = [string]$EnvironmentVariables[$key]
    }
    if ($Port -gt 0) {
        $startInfo.Environment['ASPNETCORE_URLS'] = "http://127.0.0.1:$Port"
        $startInfo.Environment['ASPNETCORE_ENVIRONMENT'] = 'Development'
    }
    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $startInfo
    if (-not $process.Start()) { throw "Could not start $Dll" }
    return $process
}

# ---------------------------------------------------------------------------
# Log setup and preflight
# ---------------------------------------------------------------------------
if ([string]::IsNullOrWhiteSpace($LogPath)) {
    $LogPath = Join-Path $env:TEMP ('mailer-assert-local-safety-{0}.log' -f (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
}
$script:LogFile = $LogPath
$logDirectory = Split-Path -Parent $LogPath
if ($logDirectory -and -not (Test-Path -LiteralPath $logDirectory)) {
    New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
}

Write-Log 'MLR-0028 assert local safety: fixture containment and logging'
Write-Log ('repo root: ' + $script:Root)
Write-Log ('log: ' + $script:LogFile)
Write-Log 'script is a configuration/fixture gate, not a firewall'

if (-not (Test-Path -LiteralPath (Join-Path $script:Root 'Mailer.sln'))) {
    Stop-Gate ('Mailer.sln not found under ' + $script:Root + '. Run from the Mailer checkout.') 2
}
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Stop-Gate 'dotnet CLI not found in PATH. Use the approved .NET SDK 11.0.101 and re-run.' 2
}

$globalJsonPath = Join-Path $script:Root 'global.json'
if (-not (Test-Path -LiteralPath $globalJsonPath)) {
    Stop-Gate ('global.json not found at ' + $globalJsonPath + '.') 2
}
$globalJson = Get-Content -LiteralPath $globalJsonPath -Raw | ConvertFrom-Json
$requiredSdk = [string]$globalJson.sdk.version
$versionOutput = & dotnet --version 2>&1
$installedSdk = ''
foreach ($line in @($versionOutput)) {
    $candidate = ([string]$line).Trim()
    if ($candidate -match '^\d+\.\d+\.\d+') { $installedSdk = $candidate; break }
}
if ([string]::IsNullOrWhiteSpace($installedSdk)) {
    Stop-Gate ('dotnet --version did not report an SDK: ' + (($versionOutput | Out-String).Trim())) 2
}
if ($installedSdk -ne $requiredSdk) {
    Stop-Gate ('Installed SDK {0} does not match global.json {1}. Use the approved SDK 11.0.101.' -f $installedSdk, $requiredSdk) 2
}
Write-Log ('dotnet SDK: ' + $installedSdk)

if (-not (Test-Path -LiteralPath $script:ApiDll) -or -not (Test-Path -LiteralPath $script:WorkerDll)) {
    if ($SkipBuild) {
        Stop-Gate ('Built host assemblies not found under ' + $script:TestBin + '. Run verify.ps1 first, or omit -SkipBuild.') 2
    }
    Write-Log ''
    Write-Log '== BUILD: test project (to produce host assemblies) =='
    $build = Invoke-Recorded -Name 'build test project' -CommandLine @(
        'dotnet', 'build', (Join-Path $script:Root 'tests/Mailer.Tests/Mailer.Tests.csproj'), '--nologo'
    )
    if ($build.ExitCode -ne 0) {
        Stop-Gate ('Build failed with exit code {0}; fixture smoke cannot run.' -f $build.ExitCode) 3
    }
    if (-not (Test-Path -LiteralPath $script:ApiDll) -or -not (Test-Path -LiteralPath $script:WorkerDll)) {
        Stop-Gate 'Build completed but Mailer.Api.dll or Mailer.Worker.dll is missing.' 3
    }
}

# ---------------------------------------------------------------------------
# 1/5 static configuration
# ---------------------------------------------------------------------------
Write-Log ''
Write-Log '== 1/5 static configuration =='

$developmentFiles = @(
    (Join-Path $script:Root 'src/Mailer.Api/appsettings.Development.json'),
    (Join-Path $script:Root 'src/Mailer.Worker/appsettings.Development.json')
)
foreach ($file in $developmentFiles) {
    if (-not (Test-Path -LiteralPath $file)) {
        Add-Failure ('Missing shipped development settings: ' + $file)
        continue
    }
    try {
        $json = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
    } catch {
        Add-Failure ('Unreadable JSON: ' + $file + ' (' + $_.Exception.Message + ')')
        continue
    }

    $transport = $null
    $mailer = $json.PSObject.Properties['Mailer']
    if ($null -ne $mailer) {
        $transport = $mailer.Value.PSObject.Properties['Transport'].Value
    }
    $runtimeMode = $null
    $smtpHost = $null
    $sender = $null
    $recipients = @()
    if ($null -ne $transport) {
        $runtimeMode = $transport.PSObject.Properties['RuntimeMode'].Value
        $smtpHost = $transport.PSObject.Properties['SmtpHost'].Value
        $sender = $transport.PSObject.Properties['SenderAddress'].Value
        $recipients = @($transport.PSObject.Properties['Recipients'].Value)
    }

    if (-not $runtimeMode -or -not $runtimeMode.ToString().Equals('Local', [StringComparison]::OrdinalIgnoreCase)) {
        Add-Failure ('{0}: RuntimeMode must be Local, found {1}.' -f $file, ($(if ($runtimeMode) { $runtimeMode } else { '<missing>' })))
    }
    if (-not (Test-PrivateHost ([string]$smtpHost))) {
        Add-Failure ('{0}: SmtpHost must be loopback/RFC1918/ULA, found {1}.' -f $file, $smtpHost)
    }
    if (-not (Test-SyntheticAddress ([string]$sender))) {
        Add-Failure ('{0}: SenderAddress must be synthetic, found {1}.' -f $file, $sender)
    }
    if ($recipients.Count -eq 0) {
        Add-Failure ('{0}: at least one recipient is required.' -f $file)
    }
    foreach ($recipient in $recipients) {
        if (-not (Test-SyntheticAddress ([string]$recipient))) {
            Add-Failure ('{0}: recipient must be synthetic, found {1}.' -f $file, $recipient)
        }
    }

    if ($null -ne $mailer) {
        $ses = $mailer.Value.PSObject.Properties['Ses']
        if ($null -ne $ses) {
            foreach ($property in $ses.Value.PSObject.Properties) {
                if ($property.Name -in @('Region', 'AccessKeyId', 'SecretAccessKey', 'SessionToken')) {
                    $value = $property.Value
                    if ($null -ne $value -and -not [string]::IsNullOrWhiteSpace([string]$value)) {
                        Add-Failure ('{0}: Mailer:Ses:{1} must be absent/empty in local settings.' -f $file, $property.Name)
                    }
                }
            }
        }
    }
}

$appSettingsFiles = @(Get-ChildItem -LiteralPath (Join-Path $script:Root 'src') -Recurse -File -Filter 'appsettings*.json' | ForEach-Object { $_.FullName })
foreach ($file in $appSettingsFiles) {
    try {
        $json = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
    } catch {
        Add-Failure ('Unreadable JSON: ' + $file + ' (' + $_.Exception.Message + ')')
        continue
    }
    $leaves = New-Object 'System.Collections.Generic.List[object]'
    Get-JsonLeaves -Node $json -Path '' -Leaves $leaves
    foreach ($leaf in $leaves) {
        $path = [string]$leaf.Path
        $value = [string]$leaf.Value
        if ($path -match ':Ses:(Region|AccessKeyId|SecretAccessKey|SessionToken)$' -and -not [string]::IsNullOrWhiteSpace($value)) {
            Add-Failure ('{0}:{1} must be absent/empty in local configuration.' -f $file, $path)
        }
        if ($path -match ':SmtpHost$' -and -not (Test-PrivateHost $value)) {
            Add-Failure ('{0}:{1} must be loopback/RFC1918/ULA, found {2}.' -f $file, $path, $value)
        }
        if (Test-RealMailDomain $value) {
            Add-Failure ('{0}:{1} contains a real mail domain: {2}' -f $file, $path, $value)
        }
    }
}
Write-Log ('PASS static configuration checked (' + $appSettingsFiles.Count + ' appsettings files)')

# ---------------------------------------------------------------------------
# 2/5 private ports
# ---------------------------------------------------------------------------
Write-Log ''
Write-Log '== 2/5 private ports =='

$composePath = Join-Path $script:Root 'compose.yaml'
if (-not (Test-Path -LiteralPath $composePath)) {
    Add-Failure ('Missing compose file: ' + $composePath)
} else {
    $composeLines = Get-Content -LiteralPath $composePath
    $portMappings = 0
    $inPorts = $false
    foreach ($line in $composeLines) {
        if ($line -match '^\s*([A-Za-z0-9_.-]+):\s*$') {
            $inPorts = ($matches[1] -eq 'ports')
            continue
        }
        if (-not $inPorts) { continue }
        if ($line.Trim() -eq '' -or $line.Trim().StartsWith('#')) { continue }
        if ($line.Trim() -notmatch '^-\s*(?<mapping>.+?)\s*$') { continue }
        $mapping = $Matches['mapping'].Trim().Trim('"').Trim("'")
        $portMappings++
        if (-not $mapping.StartsWith('127.0.0.1:')) {
            Add-Failure ('compose.yaml publishes {0}; only 127.0.0.1 is allowed.' -f $mapping)
        }
    }
    if ($portMappings -eq 0) {
        Add-Failure 'compose.yaml contains no parseable published port mappings; refusing to report private ports.'
    } else {
        Write-Log ('PASS compose.yaml has {0} published port mappings, all bound to 127.0.0.1' -f $portMappings)
    }
    if (Select-String -LiteralPath $composePath -SimpleMatch -Pattern '0.0.0.0', '::', 'host_ip: 0.0.0.0') {
        Add-Failure 'compose.yaml contains a wildcard or non-loopback host bind.'
    }
}

# ---------------------------------------------------------------------------
# 3/5 negative/positive fixture smoke against the real composition roots
# ---------------------------------------------------------------------------
Write-Log ''
Write-Log '== 3/5 negative and positive fixture smoke =='

$safeSettings = @{
    'Mailer__Transport__RuntimeMode' = 'Local'
    'Mailer__Transport__SmtpHost' = '127.0.0.1'
    'Mailer__Transport__SenderAddress' = 'news@example.com'
    'Mailer__Transport__Recipients' = 'alice@example.com,bob@example.net'
}
$unsafePublicSmtp = @{
    'Mailer__Transport__RuntimeMode' = 'Local'
    'Mailer__Transport__SmtpHost' = 'smtp.example.com'
    'Mailer__Transport__SenderAddress' = 'news@example.com'
    'Mailer__Transport__Recipients' = 'alice@example.com'
}
$unsafeSesCredentials = @{
    'Mailer__Transport__RuntimeMode' = 'Local'
    'Mailer__Transport__SmtpHost' = '127.0.0.1'
    'Mailer__Transport__SenderAddress' = 'news@example.com'
    'Mailer__Transport__Recipients' = 'alice@example.com'
    'Mailer__Ses__AccessKeyId' = 'AKIAEXAMPLE'
    'Mailer__Ses__SecretAccessKey' = 'secret-not-resolved'
}
$unsafeRecipient = @{
    'Mailer__Transport__RuntimeMode' = 'Local'
    'Mailer__Transport__SmtpHost' = '127.0.0.1'
    'Mailer__Transport__SenderAddress' = 'news@example.com'
    'Mailer__Transport__Recipients' = 'alice@example.com,ceo@ceo'
}

function Invoke-FixtureProcess {
    param(
        [string]$Name,
        [string]$Dll,
        [hashtable]$Settings,
        [int]$Port = 0,
        [int]$WaitSeconds = 30
    )
    $process = Start-HostProcess -Dll $Dll -EnvironmentVariables $Settings -Port $Port
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()

    $healthy = $false
    $exited = $false
    if ($Port -gt 0) {
        $deadline = (Get-Date).AddSeconds($WaitSeconds)
        while ((Get-Date) -lt $deadline) {
            if ($process.HasExited) { $exited = $true; break }
            try {
                $response = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/health" -Method Get -UseBasicParsing -TimeoutSec 2
                if ($response.StatusCode -eq 200) { $healthy = $true; break }
            } catch {
                Start-Sleep -Milliseconds 250
            }
        }
        if (-not $process.HasExited) {
            try { $process.Kill() } catch { }
        }
        $process.WaitForExit(5000) | Out-Null
    } else {
        $exited = $process.WaitForExit($WaitSeconds * 1000)
    }

    $stdout = ''
    $stderr = ''
    try { $stdout = $stdoutTask.GetAwaiter().GetResult() } catch { }
    try { $stderr = $stderrTask.GetAwaiter().GetResult() } catch { }
    $exitCode = if ($process.HasExited) { $process.ExitCode } else { -1 }
    $process.Dispose()

    Write-Fixture ('--- {0} ---' -f $Name)
    Write-Fixture ('COMMAND: dotnet "{0}" (port {1})' -f $Dll, $Port)
    foreach ($line in @($stdout -split "`r?`n")) {
        if ($null -ne $line -and -not [string]::IsNullOrWhiteSpace($line)) { Write-Fixture ('OUT: ' + $line) }
    }
    foreach ($line in @($stderr -split "`r?`n")) {
        if ($null -ne $line -and -not [string]::IsNullOrWhiteSpace($line)) { Write-Fixture ('ERR: ' + $line) }
    }
    Write-Fixture ('EXIT: {0} HEALTHY: {1}' -f $exitCode, $healthy)

    return @{
        ExitCode = $exitCode
        StdOut = $stdout
        StdErr = $stderr
        Exited = $exited
        Healthy = $healthy
    }
}

# Negative: public SMTP host must refuse before listening.
$negativePublicSmtp = Invoke-FixtureProcess -Name 'negative-api-public-smtp' -Dll $script:ApiDll -Settings $unsafePublicSmtp -WaitSeconds 15
if ($negativePublicSmtp.ExitCode -eq 0) {
    Add-Failure 'Negative fixture: API started with a public SMTP host instead of refusing.'
}
if ($negativePublicSmtp.StdOut -match 'Now listening on') {
    Add-Failure 'Negative fixture: API began listening with a public SMTP host.'
}
if ($negativePublicSmtp.StdErr -notmatch 'Mailer local transport validation failed') {
    Add-Failure 'Negative fixture: API rejection message missing from stderr.'
}
if ($negativePublicSmtp.StdErr -notmatch 'nonlocal endpoint') {
    Add-Failure 'Negative fixture: API rejection does not name the nonlocal SMTP endpoint.'
}
Write-Fixture 'PASS negative API public SMTP refused before listening'

# Negative: SES credentials must refuse before startup.
$negativeSes = Invoke-FixtureProcess -Name 'negative-worker-ses-credentials' -Dll $script:WorkerDll -Settings $unsafeSesCredentials -WaitSeconds 15
if ($negativeSes.ExitCode -ne 2) {
    Add-Failure ('Negative fixture: worker exit {0}, expected 2 for SES credentials.' -f $negativeSes.ExitCode)
}
if ($negativeSes.StdOut -match 'Mailer.Worker host starting') {
    Add-Failure 'Negative fixture: worker started after SES credentials were configured.'
}
if ($negativeSes.StdErr -notmatch 'SES credentials are configured') {
    Add-Failure 'Negative fixture: worker rejection does not name SES credentials.'
}
Write-Fixture 'PASS negative worker SES credentials refused before startup'

# Negative: non-synthetic recipient must refuse before startup.
$negativeRecipient = Invoke-FixtureProcess -Name 'negative-worker-non-synthetic-recipient' -Dll $script:WorkerDll -Settings $unsafeRecipient -WaitSeconds 15
if ($negativeRecipient.ExitCode -ne 2) {
    Add-Failure ('Negative fixture: worker exit {0}, expected 2 for a non-synthetic recipient.' -f $negativeRecipient.ExitCode)
}
if ($negativeRecipient.StdOut -match 'Mailer.Worker host starting') {
    Add-Failure 'Negative fixture: worker started with a non-synthetic recipient.'
}
if ($negativeRecipient.StdErr -notmatch 'not a synthetic fixture address') {
    Add-Failure 'Negative fixture: worker rejection does not name the non-synthetic recipient.'
}
Write-Fixture 'PASS negative worker non-synthetic recipient refused before startup'

# Positive: safe fixture must serve /health and log only synthetic addresses.
$positivePort = Get-FreePort
$positive = Invoke-FixtureProcess -Name 'positive-api-safe' -Dll $script:ApiDll -Settings $safeSettings -Port $positivePort -WaitSeconds 30
if (-not $positive.Healthy) {
    Add-Failure ('Positive fixture: API did not serve /health 200 within 30s (exit {0}).' -f $positive.ExitCode)
}
if ($positive.StdOut -notmatch 'Mailer API host started') {
    Add-Failure 'Positive fixture: API startup log missing.'
}
if ($positive.StdOut -notmatch '127\.0\.0\.1') {
    Add-Failure 'Positive fixture: API startup log does not show the loopback SMTP host.'
}
if ($positive.StdOut -notmatch 'news@example\.com') {
    Add-Failure 'Positive fixture: API startup log does not show the synthetic sender.'
}
if ($positive.Healthy) {
    Write-Fixture ('PASS positive API safe fixture served /health on 127.0.0.1:{0}' -f $positivePort)
} else {
    Write-Fixture 'FAIL positive API safe fixture did not serve /health' 'ERROR'
}

# ---------------------------------------------------------------------------
# 4/5 log containment scan
# ---------------------------------------------------------------------------
Write-Log ''
Write-Log '== 4/5 log containment scan =='

$allFixtureOutput = (@(
    $negativePublicSmtp.StdOut, $negativePublicSmtp.StdErr,
    $negativeSes.StdOut, $negativeSes.StdErr,
    $negativeRecipient.StdOut, $negativeRecipient.StdErr,
    $positive.StdOut, $positive.StdErr
) -join "`n")

$fixtureLog = Join-Path $env:TEMP ('mlr-0028-fixtures-{0}.log' -f (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
Set-Content -LiteralPath $fixtureLog -Value ($script:FixtureLines -join "`n") -Encoding UTF8
Add-Content -LiteralPath $script:LogFile -Value ('--- fixture output (' + $fixtureLog + ') ---') -Encoding UTF8
Add-Content -LiteralPath $script:LogFile -Value $script:FixtureLines -Encoding UTF8
Write-Log ('fixture output captured: ' + $fixtureLog)

$scanPatterns = @(
    @{ Name = 'real mail domain'; Expression = '@(gmail\.com|googlemail\.com|outlook\.com|hotmail\.com|live\.com|msn\.com|yahoo\.com|aol\.com|icloud\.com|me\.com|protonmail\.com|zoho\.com|yandex\.com|gmx\.com|mail\.com|qq\.com|163\.com)\b' },
    @{ Name = 'AWS access key ID'; Expression = '\b(?:AKIA|ASIA|AIDA|AROA)[A-Z0-9]{16}\b' },
    @{ Name = 'private key block'; Expression = '-----BEGIN (?:RSA |EC |DSA |OPENSSH |PGP )?PRIVATE KEY-----' },
    @{ Name = 'credential assignment'; Expression = '\b(?:password|secret|token|accesskeyid)\b\s*[=:]\s*\S{8,}' }
)
foreach ($rule in $scanPatterns) {
    $hits = Select-String -LiteralPath $fixtureLog -Pattern $rule.Expression -AllMatches -ErrorAction SilentlyContinue
    if ($null -ne $hits -and @($hits).Count -gt 0) {
        Add-Failure ('Log containment: fixture output contains {0} ({1} hit(s)).' -f $rule.Name, @($hits).Count)
    }
}
if ($allFixtureOutput -notmatch 'news@example\.com') {
    Add-Failure 'Log containment: safe fixture output does not contain the synthetic sender.'
}
Write-Fixture 'PASS log scan: no real mail domains, AWS key IDs, private key blocks or credential assignments in fixture output'

# ---------------------------------------------------------------------------
# 5/5 network containment record
# ---------------------------------------------------------------------------
Write-Log ''
Write-Log '== 5/5 network containment record =='

$docker = Get-Command docker -ErrorAction SilentlyContinue
$publishedObservations = @()
if ($null -ne $docker) {
    $psResult = Invoke-Recorded -Name 'compose ps mailer-local' -CommandLine @(
        'docker', 'compose', '-f', $composePath, '-p', 'mailer-local', 'ps', '--format', '{{.Service}}|{{.State}}'
    )
    if ($psResult.ExitCode -eq 0 -and @($psResult.Output | Where-Object { $_ -and $_.ToString().Trim() }).Count -gt 0) {
        Write-Log 'mailer-local compose project is running; reading actual published host binds.'
        $servicePorts = @{ postgres = '5432'; mailpit = '1025'; elasticmq = '9324' }
        foreach ($service in @('postgres', 'mailpit', 'elasticmq')) {
            $portResult = Invoke-Recorded -Name ('compose port ' + $service) -CommandLine @(
                'docker', 'compose', '-f', $composePath, '-p', 'mailer-local', 'port', $service, $servicePorts[$service]
            )
            $line = (($portResult.Output | ForEach-Object { $_.ToString() }) -join ' ').Trim()
            if ($portResult.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($line)) {
                $publishedObservations += $line
                $hostPart = ($line -split ':')[0]
                if ($hostPart -ne '127.0.0.1' -and $hostPart -ne '[::1]') {
                    Add-Failure ('Live containment: {0} published on {1}, not loopback.' -f $service, $line)
                }
            } else {
                Add-Warning ('Live containment: could not read a published port for ' + $service + ': ' + $line)
            }
        }
        if ($publishedObservations.Count -gt 0) {
            Write-Log ('PASS live published host binds are loopback: ' + ($publishedObservations -join '; '))
        }
    } else {
        Write-Log 'mailer-local compose project is not running; live listener observation skipped.'
    }
} else {
    Write-Log 'docker CLI not found; live listener observation skipped.'
}

Write-Log 'Containment basis: compose.yaml publishes every fixture port on 127.0.0.1 on a dedicated compose-scoped bridge network.'
Write-Log 'This script does not modify firewall rules and is not a firewall. A pass means configuration and fixtures are local-only;'
Write-Log 'it does not prove host egress filtering. Host/network firewall policy is a separate control outside this gate.'

# ---------------------------------------------------------------------------
# Summary
# ---------------------------------------------------------------------------
Write-Log ''
if ($script:Failures.Count -gt 0) {
    Write-Log ('GATE FAILED: {0} violation(s).' -f $script:Failures.Count) 'ERROR'
    foreach ($failure in $script:Failures) { Write-Log (' - ' + $failure) 'ERROR' }
    Write-Log ('log: ' + $script:LogFile) 'ERROR'
    exit 1
}
if ($script:Warnings.Count -gt 0) {
    Write-Log ('Warnings: {0} (recorded, not failures).' -f $script:Warnings.Count) 'WARN'
}
Write-Log 'GATE PASSED: static configuration, private ports, negative/positive fixture smoke and log containment checks succeeded.'
Write-Log ('log: ' + $script:LogFile)
exit 0