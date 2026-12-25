<#
.SYNOPSIS
    Back up one disposable local PostgreSQL database with pg_dump.

.DESCRIPTION
    MLR-0129: local backup artifact for the Mailer disposable local database.

    Writes a custom-format pg_dump archive plus a JSON timing record (RPO:
    backup start/end, duration, size, SHA-256 and archive entry count).

    Safety rules (fail closed):
      * The target host must be loopback (127.0.0.1, ::1 or localhost).
      * Production-like targets (rds.amazonaws.com, .amazonaws.com, prod,
        production, primary) are refused.
      * An existing artifact is refused unless -Force is supplied.
    pg_dump is read-only; workers may be running during the dump. This script
    does not stop workers and does not send mail.

.PARAMETER ConnectionString
    PostgreSQL keyword/value or URI connection string. The host must be loopback.

.PARAMETER BackupDirectory
    Directory that receives the .dump artifact and the JSON record.

.PARAMETER BackupName
    Artifact file name. Default: mailer-backup.dump (an existing artifact is
    refused unless -Force is supplied).

.PARAMETER ToolPath
    Directory containing pg_dump/pg_restore. Defaults to PATH.

.PARAMETER Force
    Overwrite an existing artifact.

.PARAMETER LogPath
    Transcript path. Default: timestamped file under %TEMP%.

.EXAMPLE
    .\local-backup.ps1 -ConnectionString 'Host=127.0.0.1;Port=55432;Database=mlr0129_src;Username=postgres' -BackupDirectory C:\temp\mlr0129 -ToolPath 'C:\Program Files\PostgreSQL\18\bin'

.NOTES
    Exit codes: 0 success; 2 precondition/tooling failure; 3 safety refusal; 4 pg_dump failure.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ConnectionString,

    [Parameter(Mandatory = $true)]
    [string]$BackupDirectory,

    [string]$BackupName = '',

    [string]$ToolPath = '',

    [switch]$Force,

    [string]$LogPath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:ExitSuccess = 0
$script:ExitPrecondition = 2
$script:ExitSafety = 3
$script:ExitTool = 4

function Write-Log {
    param([string]$Message, [string]$Level = 'INFO')
    $line = '{0} [{1}] {2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Level, $Message
    Write-Host $line
    Add-Content -LiteralPath $script:LogFile -Value $line -Encoding UTF8
}

function Stop-Run {
    param([int]$Code, [string]$Message)
    Write-Log $Message 'ERROR'
    Write-Log ('RESULT: failure exit {0}' -f $Code) 'ERROR'
    exit $Code
}

function Invoke-Native {
    param([string]$Exe, [string[]]$Arguments)
    Write-Log ('COMMAND: ' + $Exe + ' ' + ($Arguments -join ' '))
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $Exe @Arguments 2>&1
        $exitCode = $LASTEXITCODE
    } catch {
        $exitCode = 127
        $output = @('Unable to execute: ' + $_.Exception.Message)
    } finally {
        $ErrorActionPreference = $previous
    }
    foreach ($line in @($output)) {
        if ($null -ne $line -and -not [string]::IsNullOrWhiteSpace([string]$line)) {
            Write-Log ('  ' + $line.ToString())
        }
    }
    Write-Log ('EXIT: {0}' -f $exitCode)
    return @{ Output = @($output); ExitCode = $exitCode }
}

function Get-ConnectionStringParts {
    param([string]$Value)
    $parts = @{
        Host = ''
        Port = ''
        Database = ''
        Username = ''
        Password = ''
    }
    $trimmed = $Value.Trim()
        $trimmed = [regex]::Replace($trimmed, '(?<=\S)\s+(?=(?:host|port|dbname|database|user|username|password)\s*=)', ';')
        if ($trimmed -match '^(?i:post(?:gres)?)://') {
        $uri = $null
        if (-not [System.Uri]::TryCreate($trimmed, [System.UriKind]::Absolute, [ref]$uri)) {
            return $null
        }
        $parts.Host = $uri.Host
        if ($uri.Port -gt 0) { $parts.Port = [string]$uri.Port }
        if ($uri.AbsolutePath -and $uri.AbsolutePath.Length -gt 1) {
            $parts.Database = $uri.AbsolutePath.TrimStart('/')
        }
        $userInfo = $uri.UserInfo
        if ($userInfo) {
            $decoded = [System.Uri]::UnescapeDataString($userInfo)
            $sep = $decoded.IndexOf(':')
            if ($sep -gt 0) {
                $parts.Username = $decoded.Substring(0, $sep)
                $parts.Password = $decoded.Substring($sep + 1)
            } else {
                $parts.Username = $decoded
            }
        }
        return $parts
    }

    foreach ($pair in $trimmed.Split(';')) {
        if ([string]::IsNullOrWhiteSpace($pair)) { continue }
        $eq = $pair.IndexOf('=')
        if ($eq -le 0) { continue }
        $key = $pair.Substring(0, $eq).Trim()
        $val = $pair.Substring($eq + 1).Trim()
        if ($val.Length -ge 2 -and (($val.StartsWith('"') -and $val.EndsWith('"')) -or ($val.StartsWith("'") -and $val.EndsWith("'")))) {
            $val = $val.Substring(1, $val.Length - 2)
        }
        switch ($key.ToLowerInvariant()) {
            'host' { $parts.Host = $val }
            'port' { $parts.Port = $val }
            'dbname' { $parts.Database = $val }
            'database' { $parts.Database = $val }
            'user' { $parts.Username = $val }
            'username' { $parts.Username = $val }
            'password' { $parts.Password = $val }
        }
    }
    return $parts
}

function Test-IsLoopbackHost {
    param([string]$HostName)
    if ([string]::IsNullOrWhiteSpace($HostName)) { return $false }
    $value = $HostName.Trim()
    if ($value.StartsWith('[') -and $value.EndsWith(']')) { $value = $value.Substring(1, $value.Length - 2) }
    if ($value.Equals('localhost', [StringComparison]::OrdinalIgnoreCase) -or $value.EndsWith('.localhost', [StringComparison]::OrdinalIgnoreCase)) { return $true }
    $address = $null
    if (-not [System.Net.IPAddress]::TryParse($value, [ref]$address)) { return $false }
    if ($address.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetworkV6) {
        return $address.Equals([System.Net.IPAddress]::IPv6Loopback)
    }
    $bytes = $address.GetAddressBytes()
    return ($bytes[0] -eq 127)
}

function Test-IsProductionLike {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $false }
    return ($Value -match '(?i)(rds\.amazonaws\.com|amazonaws\.com|prod(?:uction)?|primary)')
}

function Format-SafeConnectionString {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return '<empty>' }
    return [regex]::Replace($Value, '(?i)(password\s*=\s*)([^;]+)', '$1***')
}

function Get-ArchiveTableCount {
    param([string]$RestoreExe, [string]$DumpFile)
    $result = Invoke-Native -Exe $RestoreExe -Arguments @('--list', $DumpFile)
    if ($result.ExitCode -ne 0) { return -1 }
    $count = 0
    foreach ($line in @($result.Output)) {
        if ($null -eq $line) { continue }
        if ([string]$line -match '^\s*\d+;\s*\d+\s+\d+\s+TABLE\s') { $count++ }
    }
    return $count
}

# ---------------------------------------------------------------------------
# Log setup and preflight
# ---------------------------------------------------------------------------
if ([string]::IsNullOrWhiteSpace($LogPath)) {
    $LogPath = Join-Path $env:TEMP ('mailer-local-backup-{0}.log' -f (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
}
$script:LogFile = $LogPath
$logDirectory = Split-Path -Parent $LogPath
if ($logDirectory -and -not (Test-Path -LiteralPath $logDirectory)) {
    New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
}

Write-Log 'MLR-0129 local backup: pg_dump artifact + RPO record'
Write-Log ('connection: ' + (Format-SafeConnectionString $ConnectionString))
Write-Log ('backup directory: ' + $BackupDirectory)

if (-not (Test-Path -LiteralPath $BackupDirectory)) {
    try {
        New-Item -ItemType Directory -Path $BackupDirectory -Force | Out-Null
    } catch {
        Stop-Run $script:ExitPrecondition ('Could not create backup directory ' + $BackupDirectory + ': ' + $_.Exception.Message)
    }
}

$toolDirectory = $ToolPath
if ([string]::IsNullOrWhiteSpace($toolDirectory)) { $toolDirectory = $env:PATH }
$toolLabel = if ([string]::IsNullOrWhiteSpace($ToolPath)) { 'PATH' } else { $ToolPath }
if ([string]::IsNullOrWhiteSpace($toolDirectory)) { Stop-Run $script:ExitPrecondition 'No tool path available for pg_dump/pg_restore.' }
$pgDump = Join-Path $toolDirectory 'pg_dump.exe'
if (-not (Test-Path -LiteralPath $pgDump)) { $pgDump = 'pg_dump' }
$pgRestore = Join-Path $toolDirectory 'pg_restore.exe'
if (-not (Test-Path -LiteralPath $pgRestore)) { $pgRestore = 'pg_restore' }

if (-not (Get-Command $pgDump -ErrorAction SilentlyContinue)) {
    Stop-Run $script:ExitPrecondition ('pg_dump not found (looked in ' + $toolLabel + '). Set -ToolPath to the PostgreSQL bin directory.')
}
if (-not (Get-Command $pgRestore -ErrorAction SilentlyContinue)) {
    Stop-Run $script:ExitPrecondition ('pg_restore not found (looked in ' + $toolLabel + '). Set -ToolPath to the PostgreSQL bin directory.')
}

# ---------------------------------------------------------------------------
# Target validation
# ---------------------------------------------------------------------------
$parts = Get-ConnectionStringParts -Value $ConnectionString
if ($null -eq $parts) {
    Stop-Run $script:ExitPrecondition 'Connection string is not a parseable keyword/value or URI string.'
}
if ([string]::IsNullOrWhiteSpace($parts.Host)) {
    Stop-Run $script:ExitPrecondition 'Connection string has no host; a loopback host is required.'
}
if (-not (Test-IsLoopbackHost -HostName $parts.Host)) {
    Stop-Run $script:ExitSafety ('Refusing non-loopback backup target host: ' + $parts.Host)
}
if (Test-IsProductionLike -Value $parts.Host) {
    Stop-Run $script:ExitSafety ('Refusing production-like backup target host: ' + $parts.Host)
}
if (-not [string]::IsNullOrWhiteSpace($parts.Database) -and (Test-IsProductionLike -Value $parts.Database)) {
    Stop-Run $script:ExitSafety ('Refusing production-like backup target database name: ' + $parts.Database)
}
$targetLabel = 'host=' + $parts.Host + $(if ($parts.Port) { ':' + $parts.Port } else { '' })

if ([string]::IsNullOrWhiteSpace($BackupName)) {
    $BackupName = 'mailer-backup.dump'
}
$backupPath = Join-Path $BackupDirectory $BackupName
if (Test-Path -LiteralPath $backupPath) {
    if (-not $Force) {
        Stop-Run $script:ExitSafety ('Artifact already exists: ' + $backupPath + ' (use -Force to overwrite).')
    }
    Write-Log ('Overwriting existing artifact because -Force was supplied: ' + $backupPath)
}

# ---------------------------------------------------------------------------
# Backup
# ---------------------------------------------------------------------------
$targetArgs = New-Object 'System.Collections.Generic.List[string]'
if (-not [string]::IsNullOrWhiteSpace($parts.Host)) { $targetArgs.Add('-h'); $targetArgs.Add($parts.Host) }
if (-not [string]::IsNullOrWhiteSpace($parts.Port)) { $targetArgs.Add('-p'); $targetArgs.Add($parts.Port) }
if (-not [string]::IsNullOrWhiteSpace($parts.Username)) { $targetArgs.Add('-U'); $targetArgs.Add($parts.Username) }
if (-not [string]::IsNullOrWhiteSpace($parts.Database)) { $targetArgs.Add('-d'); $targetArgs.Add($parts.Database) }
if (-not [string]::IsNullOrWhiteSpace($parts.Password)) { $env:PGPASSWORD = $parts.Password }

$startedUtc = (Get-Date).ToUniversalTime()
$stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
$dumpResult = Invoke-Native -Exe $pgDump -Arguments (@(
    '--format=custom',
    '--no-owner',
    '--no-privileges',
        '--file',
        $backupPath
    ) + $targetArgs.ToArray())
$stopwatch.Stop()

if ($dumpResult.ExitCode -ne 0) {
    if (Test-Path -LiteralPath $backupPath) {
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction SilentlyContinue
    }
    Stop-Run $script:ExitTool ('pg_dump failed with exit code ' + $dumpResult.ExitCode + '; partial artifact removed.')
}
if (-not (Test-Path -LiteralPath $backupPath)) {
    Stop-Run $script:ExitTool 'pg_dump reported success but the artifact is missing.'
}
$item = Get-Item -LiteralPath $backupPath
if ($item.Length -le 0) {
    Remove-Item -LiteralPath $backupPath -Force -ErrorAction SilentlyContinue
    Stop-Run $script:ExitTool 'pg_dump produced an empty artifact.'
}

$tableCount = Get-ArchiveTableCount -RestoreExe $pgRestore -DumpFile $backupPath
if ($tableCount -lt 0) {
    Remove-Item -LiteralPath $backupPath -Force -ErrorAction SilentlyContinue
    Stop-Run $script:ExitTool 'pg_restore --list rejected the generated archive; artifact removed.'
}

$sha256 = (Get-FileHash -LiteralPath $backupPath -Algorithm SHA256).Hash
$completedUtc = (Get-Date).ToUniversalTime()

$summary = [pscustomobject]@{
    story              = 'MLR-0129'
    operation          = 'backup'
    artifact           = $backupPath
    artifactName       = $BackupName
    bytes              = [int64]$item.Length
    sha256             = $sha256
    archiveEntries     = $tableCount
    rpo                = [pscustomobject]@{
        startedUtc       = $startedUtc.ToString('o')
        completedUtc     = $completedUtc.ToString('o')
        durationMs       = [int64]$stopwatch.ElapsedMilliseconds
    }
    source             = [pscustomobject]@{
        host     = $parts.Host
        port     = $parts.Port
        database = $parts.Database
        username = $parts.Username
    }
    tool               = 'pg_dump'
    completedAtUtc     = $completedUtc.ToString('o')
}

$summaryJson = $summary | ConvertTo-Json -Depth 5
Write-Log 'SUMMARY:'
Write-Log $summaryJson
Write-Host $summaryJson

$reportPath = Join-Path $BackupDirectory ($BackupName -replace '\.dump$', '.json')
Set-Content -LiteralPath $reportPath -Value $summaryJson -Encoding UTF8
Write-Log ('RPO record written: ' + $reportPath)
Write-Log ('PASS backup exit 0: {0} bytes, {1} archive entries, sha256 {2}' -f $item.Length, $tableCount, $sha256)
exit $script:ExitSuccess