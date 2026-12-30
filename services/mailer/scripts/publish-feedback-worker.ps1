<#
.SYNOPSIS
    Publishes a framework-dependent win-x64 .NET 11 Mailer.Feedback.Worker artifact to disposable local output (MLR-0272).

.DESCRIPTION
    Rehearses a disabled Windows worker release locally without registering, starting,
    or deploying any Windows service and without creating an AWS or database client.
    Produces a framework-dependent win-x64 net11.0 publish output in a disposable
    directory, records the complete file inventory and runtime prerequisites in publish-manifest.json,
    and optionally rehearses disabled startup against the published executable.

.PARAMETER Verify
    Check an existing output tree against its receipt without publishing or making changes.

.PARAMETER ProjectPath
    Path to Mailer.Feedback.Worker.csproj, relative to services/mailer or absolute.

.PARAMETER Configuration
    Build configuration. Default: Release.

.PARAMETER RuntimeIdentifier
    Target RID. Default: win-x64.

.PARAMETER Framework
    Target framework moniker. Default: net11.0.

.PARAMETER OutputPath
    Fresh disposable output directory. Default: a unique folder under %TEMP%.

.PARAMETER ManifestPath
    New path for the JSON digest and prerequisite manifest. Default: <OutputPath>\publish-manifest.json.

.PARAMETER SkipStartupCheck
    Skip executing the published executable in disabled-route mode.

.PARAMETER CleanUp
    Delete OutputPath after completing publish, manifest recording, and startup check.
#>
[CmdletBinding(DefaultParameterSetName = 'Publish')]
param(
    [Parameter(ParameterSetName = 'Publish')]
    [string]$ProjectPath = 'src/Mailer.Feedback.Worker/Mailer.Feedback.Worker.csproj',
    [Parameter(ParameterSetName = 'Publish')]
    [string]$Configuration = 'Release',
    [Parameter(ParameterSetName = 'Publish')]
    [string]$RuntimeIdentifier = 'win-x64',
    [Parameter(ParameterSetName = 'Publish')]
    [string]$Framework = 'net11.0',
    [Parameter(ParameterSetName = 'Publish')]
    [Parameter(Mandatory, ParameterSetName = 'Verify')]
    [string]$OutputPath = '',
    [string]$ManifestPath = '',
    [Parameter(Mandatory, ParameterSetName = 'Verify')]
    [switch]$Verify,
    [Parameter(ParameterSetName = 'Publish')]
    [switch]$SkipStartupCheck,
    [Parameter(ParameterSetName = 'Publish')]
    [switch]$CleanUp
)

$ErrorActionPreference = 'Stop'

function Get-LocalPublishPath {
    param([string]$Path)

    $provider = $null
    $drive = $null
    $absolute = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath(
        $Path, [ref]$provider, [ref]$drive)
    if ($provider.Name -ne 'FileSystem') {
        throw "Publish paths must use the local filesystem: $Path"
    }
    $absolute = [System.IO.Path]::GetFullPath($absolute)
    if ($absolute.StartsWith('\\') -or
        [System.IO.DriveInfo]::new([System.IO.Path]::GetPathRoot($absolute)).DriveType -eq [System.IO.DriveType]::Network) {
        throw "Publish paths must use the local filesystem: $Path"
    }

    for ($part = $absolute; $part; $part = [System.IO.Path]::GetDirectoryName($part)) {
        $item = Get-Item -LiteralPath $part -Force -ErrorAction SilentlyContinue
        if ($null -ne $item -and ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
            throw "Publish paths cannot traverse reparse points: $part"
        }
    }
    return $absolute
}

function New-OwnedPublishDirectory {
    param([string]$Path)

    $directory = New-Item -ItemType Directory -Path $Path
    $ownerId = [guid]::NewGuid().ToString('N')
    $markerPath = Join-Path $directory.FullName ('.mailer-publish-{0}.owner' -f $ownerId)
    $marker = [System.IO.File]::Open(
        $markerPath, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($ownerId)
        $marker.Write($bytes, 0, $bytes.Length)
    }
    finally {
        $marker.Dispose()
    }
    return [pscustomobject]@{ Path = $directory.FullName; MarkerPath = $markerPath; OwnerId = $ownerId }
}

function Remove-OwnedPublishDirectory {
    param([pscustomobject]$Owner)

    if ($null -eq $Owner) {
        return
    }

    try {
        $path = Get-LocalPublishPath $Owner.Path
        if (-not (Test-Path -LiteralPath $path -PathType Container)) {
            return
        }
        $resolved = (Resolve-Path -LiteralPath $path).ProviderPath
        $markerPath = Get-LocalPublishPath $Owner.MarkerPath
        if ($resolved -ne $Owner.Path -or
            [System.IO.Path]::GetDirectoryName($markerPath) -ne $resolved -or
            -not [System.IO.File]::Exists($markerPath) -or
            [System.IO.File]::ReadAllText($markerPath) -cne $Owner.OwnerId) {
            throw "The destination is no longer owned by this publish run."
        }

        $pending = [System.Collections.Generic.Stack[string]]::new()
        $pending.Push($resolved)
        while ($pending.Count -gt 0) {
            foreach ($item in Get-ChildItem -LiteralPath ($pending.Pop()) -Force) {
                if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
                    throw "Cleanup encountered a reparse point: $($item.FullName)"
                }
                if ($item.PSIsContainer) {
                    $pending.Push($item.FullName)
                }
            }
        }

        $markerPath = Get-LocalPublishPath $markerPath
        if ([System.IO.File]::ReadAllText($markerPath) -cne $Owner.OwnerId) {
            throw "The destination is no longer owned by this publish run."
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
    catch {
        Write-Warning "Could not safely clean $($Owner.Path): $_"
    }
}

function Get-PublishFileSha256 {
    param([string]$Path)

    $algorithm = [System.Security.Cryptography.SHA256]::Create()
    try {
        $file = [System.IO.File]::OpenRead($Path)
        try {
            return [BitConverter]::ToString($algorithm.ComputeHash($file)).Replace('-', '').ToLowerInvariant()
        }
        finally {
            $file.Dispose()
        }
    }
    finally {
        $algorithm.Dispose()
    }
}

function Get-PublishPathSpelling {
    param([string]$Path)

    $pathOnDisk = Get-LocalPublishPath $Path
    if (-not (Test-Path -LiteralPath $pathOnDisk)) {
        throw "Publish path not found: $pathOnDisk"
    }
    $parent = [System.IO.Path]::GetPathRoot($pathOnDisk)
    $parts = $pathOnDisk.Substring($parent.Length).Split(
        [char[]]@([System.IO.Path]::DirectorySeparatorChar), [StringSplitOptions]::RemoveEmptyEntries)
    foreach ($part in $parts) {
        $candidates = @(Get-ChildItem -LiteralPath $parent -Force | Where-Object {
            [string]::Equals($_.Name, $part, [StringComparison]::OrdinalIgnoreCase)
        })
        $exact = @($candidates | Where-Object { [string]::Equals($_.Name, $part, [StringComparison]::Ordinal) })
        if ($exact.Count -eq 1) {
            $parent = $exact[0].FullName
        }
        elseif ($candidates.Count -eq 1) {
            $parent = $candidates[0].FullName
        }
        else {
            throw "Could not determine the exact publish path: $pathOnDisk"
        }
    }
    return $parent
}

function Get-PublishInventory {
    param([string]$Directory, [string[]]$ExcludedPaths)

    $rootPath = Get-PublishPathSpelling $Directory
    $separator = [System.IO.Path]::DirectorySeparatorChar
    $prefix = $rootPath.TrimEnd($separator) + $separator
    $pending = [System.Collections.Generic.Stack[string]]::new()
    $pending.Push($rootPath)
    $files = [System.Collections.Generic.SortedDictionary[string,System.IO.FileInfo]]::new([StringComparer]::Ordinal)
    $excluded = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($path in $ExcludedPaths) {
        if ($path -and (Test-Path -LiteralPath $path -PathType Leaf)) {
            $null = $excluded.Add((Get-PublishPathSpelling $path))
        }
    }
    while ($pending.Count -gt 0) {
        foreach ($item in Get-ChildItem -LiteralPath ($pending.Pop()) -Force) {
            if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
                throw "Publish inventory cannot traverse reparse points: $($item.FullName)"
            }
            if ($item.PSIsContainer) {
                $pending.Push($item.FullName)
            }
            elseif (-not $excluded.Contains($item.FullName)) {
                $relative = $item.FullName.Substring($prefix.Length).Replace($separator, [char]'/')
                $files.Add($relative, $item)
            }
        }
    }

    foreach ($entry in $files.GetEnumerator()) {
        [ordered]@{
            path = $entry.Key
            bytes = $entry.Value.Length
            sha256 = Get-PublishFileSha256 $entry.Value.FullName
        }
    }
}

function Confirm-PublishInventory {
    param([string]$Directory, [string]$ReceiptPath)

    if (-not (Test-Path -LiteralPath $Directory -PathType Container)) {
        throw "Publish output directory not found: $Directory"
    }
    $ReceiptPath = Get-PublishPathSpelling $ReceiptPath
    $receipt = Get-Content -LiteralPath $ReceiptPath -Raw | ConvertFrom-Json
    if ($receipt.artifactInventoryVersion -ne 1 -or -not $receipt.artifactInventory) {
        throw 'Publish receipt has an unsupported or empty artifact inventory.'
    }

    $markerPath = $null
    if ($null -ne $receipt.artifactCleanupMarker) {
        if ($receipt.artifactCleanupMarker -isnot [string] -or
            $receipt.artifactCleanupMarker -cnotmatch '\A\.mailer-publish-([0-9a-f]{32})\.owner\z') {
            throw 'Publish receipt has an invalid cleanup marker.'
        }
        $ownerId = $Matches[1]
        $markerPath = Get-LocalPublishPath (Join-Path $Directory $receipt.artifactCleanupMarker)
        if (Test-Path -LiteralPath $markerPath) {
            $marker = Get-Item -LiteralPath $markerPath -Force
            if ($marker.PSIsContainer -or $marker.Length -ne 32 -or
                -not [string]::Equals([System.IO.File]::ReadAllText($markerPath), $ownerId, [StringComparison]::Ordinal)) {
                throw 'Publish cleanup marker does not match the receipt.'
            }
        }
    }

    $expected = @($receipt.artifactInventory)
    $actual = @(Get-PublishInventory -Directory $Directory -ExcludedPaths @($ReceiptPath, $markerPath))
    if ($expected.Count -ne $actual.Count) {
        throw "Publish inventory count changed. Expected $($expected.Count), found $($actual.Count)."
    }

    for ($index = 0; $index -lt $actual.Count; $index++) {
        $file = $actual[$index]
        $record = $expected[$index]
        if ($record.path -isnot [string] -or
            -not [string]::Equals($record.path, $file.path, [StringComparison]::Ordinal) -or
            ($record.bytes -isnot [int] -and $record.bytes -isnot [long]) -or
            $record.bytes -ne $file.bytes -or $record.sha256 -isnot [string] -or
            -not [string]::Equals($record.sha256, $file.sha256, [StringComparison]::Ordinal)) {
            throw "Publish inventory differs at $($file.path)."
        }
    }

    Write-Output "Verified $($actual.Count) publish files against the supplied receipt."
}

function Invoke-DisabledStartupProcess {
    param([System.Diagnostics.ProcessStartInfo]$StartInfo, [int]$TimeoutMilliseconds)

    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    $process = [System.Diagnostics.Process]::Start($StartInfo)
    if ($null -eq $process) {
        throw 'Could not start the disabled worker rehearsal.'
    }

    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $remaining = [int][Math]::Max(0, $TimeoutMilliseconds - $clock.ElapsedMilliseconds)
        if (-not $process.WaitForExit($remaining)) {
            throw "Disabled startup rehearsal timed out after $TimeoutMilliseconds ms."
        }

        $remaining = [int][Math]::Max(0, $TimeoutMilliseconds - $clock.ElapsedMilliseconds)
        $streams = [System.Threading.Tasks.Task[]]@($stdout, $stderr)
        if (-not [System.Threading.Tasks.Task]::WaitAll($streams, $remaining)) {
            throw "Disabled startup rehearsal timed out waiting for output after $TimeoutMilliseconds ms."
        }

        return [pscustomobject]@{
            ExitCode = $process.ExitCode
            Stdout = $stdout.GetAwaiter().GetResult().Trim()
            Stderr = $stderr.GetAwaiter().GetResult().Trim()
        }
    }
    finally {
        try {
            if (-not $process.HasExited) {
                try {
                    $process.Kill()
                    $null = $process.WaitForExit(2000)
                }
                catch [System.InvalidOperationException] {
                    if (-not $process.HasExited) { throw }
                }
            }
        }
        finally {
            $process.StandardOutput.Dispose()
            $process.StandardError.Dispose()
            $process.Dispose()
        }
    }
}

function Get-ObservedGitOutput {
    param([string]$Git, [string]$Directory, [string[]]$Arguments)

    # Windows PowerShell treats native stderr as an error record even when it is redirected.
    $ErrorActionPreference = 'Continue'
    $lines = @(& $Git --no-optional-locks --no-replace-objects -c core.fsmonitor=false -C $Directory @Arguments 2>$null)
    return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Lines = $lines }
}

function Get-ObservedGitOrigin {
    param([string]$Origin)

    $uri = $null
    if ([uri]::TryCreate($Origin, [UriKind]::Absolute, [ref]$uri) -and
        $uri.Scheme -in @('https', 'http', 'ssh') -and $uri.Host -and
        $uri.AbsolutePath -cmatch '\A/[A-Za-z0-9._/-]+\z') {
        $parts = [UriComponents]::SchemeAndServer -bor [UriComponents]::Path
        return $uri.GetComponents($parts, [UriFormat]::UriEscaped)
    }
    if ($Origin -cmatch '\A[A-Za-z0-9._-]+@([A-Za-z0-9.-]+):([A-Za-z0-9._/-]+)\z') {
        return "ssh://$($Matches[1])/$($Matches[2].TrimStart('/'))"
    }
    return $null
}

function Get-PublishSourceSnapshot {
    param([string]$Project)

    $git = Get-Command git.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    $unknown = [ordered]@{ available = $false }
    if ($null -eq $git) {
        return $unknown
    }
    $projectPath = Get-PublishPathSpelling $Project
    $directory = [System.IO.Path]::GetDirectoryName($projectPath)
    $localVariables = Get-ObservedGitOutput $git.Source $directory @('rev-parse', '--local-env-vars')
    if ($localVariables.ExitCode -ne 0) {
        throw 'Could not determine Git repository overrides for source observation.'
    }

    $environment = @{}
    try {
        foreach ($name in @($localVariables.Lines + @('GIT_NAMESPACE', 'GIT_CEILING_DIRECTORIES') | Select-Object -Unique)) {
            if ($name -notmatch '\AGIT_[A-Z0-9_]+\z') { continue }
            $environment[$name] = [Environment]::GetEnvironmentVariable($name)
            [Environment]::SetEnvironmentVariable($name, $null, [EnvironmentVariableTarget]::Process)
        }
        $top = Get-ObservedGitOutput $git.Source $directory @('rev-parse', '--show-toplevel')
        if ($top.ExitCode -ne 0 -or $top.Lines.Count -ne 1) {
            return $unknown
        }
        $repo = Get-PublishPathSpelling $top.Lines[0]
        $prefix = $repo.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
        if (-not $projectPath.StartsWith($prefix, [StringComparison]::Ordinal)) {
            throw 'The publish project is outside its observed Git repository.'
        }

        $head = Get-ObservedGitOutput $git.Source $repo @('rev-parse', '--verify', 'HEAD^{commit}')
        if ($head.ExitCode -ne 0 -or $head.Lines.Count -ne 1) {
            return $unknown
        }
        $revision = $head.Lines[0]
        $tree = Get-ObservedGitOutput $git.Source $repo @('rev-parse', '--verify', ($revision + '^{tree}'))
        $branch = Get-ObservedGitOutput $git.Source $repo @('symbolic-ref', '--quiet', '--short', 'HEAD')
        $origin = Get-ObservedGitOutput $git.Source $repo @('config', '--local', '--no-includes', '--get', 'remote.origin.url')
        $status = Get-ObservedGitOutput $git.Source $repo @('status', '--porcelain=v1', '--untracked-files=normal', '--ignore-submodules=none')
        if ($tree.ExitCode -ne 0 -or $tree.Lines.Count -ne 1 -or $status.ExitCode -ne 0) {
            throw 'Could not determine the observed Git tree or worktree state.'
        }
        return [ordered]@{
            available = $true
            projectRelativePath = $projectPath.Substring($prefix.Length).Replace('\', '/')
            commit = $revision
            tree = $tree.Lines[0]
            branch = if ($branch.ExitCode -eq 0) { $branch.Lines[0] } else { $null }
            origin = if ($origin.ExitCode -eq 0) { Get-ObservedGitOrigin $origin.Lines[0] } else { $null }
            clean = ($status.Lines.Count -eq 0)
        }
    }
    finally {
        foreach ($name in $environment.Keys) {
            [Environment]::SetEnvironmentVariable($name, $environment[$name], [EnvironmentVariableTarget]::Process)
        }
    }
}

function Confirm-PublishSource {
    param([System.Collections.IDictionary]$Before, [System.Collections.IDictionary]$After)

    foreach ($field in @('available', 'projectRelativePath', 'commit', 'tree', 'branch', 'origin')) {
        if (-not [string]::Equals([string]$Before[$field], [string]$After[$field], [StringComparison]::Ordinal)) {
            throw 'Git source identity changed during publish or startup rehearsal.'
        }
    }

    return [ordered]@{
        observation = 'local-rehearsal'
        available = $After.available
        projectRelativePath = $After.projectRelativePath
        commit = $After.commit
        tree = $After.tree
        branch = $After.branch
        origin = $After.origin
        worktreeCleanBefore = $Before.clean
        worktreeCleanAfter = $After.clean
    }
}

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $env:TEMP ('mailer-feedback-worker-publish-{0:N}' -f [guid]::NewGuid())
}
$OutputPath = Get-LocalPublishPath $OutputPath

if ([string]::IsNullOrWhiteSpace($ManifestPath)) {
    $ManifestPath = Join-Path $OutputPath 'publish-manifest.json'
}
$ManifestPath = Get-LocalPublishPath $ManifestPath

if ($Verify) {
    Confirm-PublishInventory -Directory $OutputPath -ReceiptPath $ManifestPath
    return
}

$serviceRoot = Split-Path -Parent $PSScriptRoot
$resolvedProject = if ([System.IO.Path]::IsPathRooted($ProjectPath)) {
    $ProjectPath
} else {
    Join-Path $serviceRoot $ProjectPath
}

if (-not (Test-Path -LiteralPath $resolvedProject)) {
    throw "Project file not found: $resolvedProject"
}

if (Test-Path -LiteralPath $OutputPath) {
    throw "Publish output already exists: $OutputPath"
}
if ($ManifestPath -eq $OutputPath -or (Test-Path -LiteralPath $ManifestPath)) {
    throw "Publish manifest destination is already in use: $ManifestPath"
}

$sourceBefore = Get-PublishSourceSnapshot $resolvedProject
$publishDirectory = $null
$startupDirectory = $null
try {
    if ($CleanUp) {
        $publishDirectory = New-OwnedPublishDirectory $OutputPath
    }
    else {
        New-Item -ItemType Directory -Path $OutputPath | Out-Null
    }
    $publishArgs = @(
        'publish', $resolvedProject,
        '--disable-build-servers',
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

    $exeHash = Get-PublishFileSha256 $exePath
    $dllHash = Get-PublishFileSha256 $dllPath
    $runtimeConfigHash = Get-PublishFileSha256 $runtimeConfigPath

    $exeInfo = Get-Item -LiteralPath $exePath
    $dllInfo = Get-Item -LiteralPath $dllPath

    $installedNet11Runtimes = @(& dotnet --list-runtimes 2>$null | Where-Object { $_ -match '^Microsoft\.NETCore\.App\s+11\.' })

    $startupExecuted = $false
    $startupExitCode = $null
    $startupStdout = ''
    $startupStderr = ''

    if (-not $SkipStartupCheck) {
        $startupPath = Get-LocalPublishPath (Join-Path $env:TEMP ('mailer-feedback-worker-rehearsal-{0:N}' -f [guid]::NewGuid()))
        $startupDirectory = New-OwnedPublishDirectory $startupPath

        $psi = [System.Diagnostics.ProcessStartInfo]::new()
        $psi.FileName = $exePath
        $psi.WorkingDirectory = $startupDirectory.Path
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

        $startup = Invoke-DisabledStartupProcess -StartInfo $psi -TimeoutMilliseconds 30000
        $startupStdout = $startup.Stdout
        $startupStderr = $startup.Stderr
        $startupExecuted = $true
        $startupExitCode = $startup.ExitCode
        if ($startupExitCode -ne 0) {
            throw "Disabled startup rehearsal failed with exit code $startupExitCode. Stderr: $startupStderr"
        }

        if ($startupStdout -notmatch 'live provider route is disabled at release\. Halting safely before creating AWS clients\.') {
            throw "Unexpected disabled startup output: $startupStdout"
        }
    }

    $source = Confirm-PublishSource -Before $sourceBefore -After (Get-PublishSourceSnapshot $resolvedProject)
    $manifest = [ordered]@{
        story                = 'MLR-0272'
        artifactInventoryVersion = 1
        artifactCleanupMarker = if ($null -ne $publishDirectory) {
            [System.IO.Path]::GetFileName($publishDirectory.MarkerPath)
        } else { $null }
        artifactInventory    = @(Get-PublishInventory -Directory $OutputPath -ExcludedPaths @(
            $ManifestPath, $publishDirectory.MarkerPath))
        publishedAtUtc       = (Get-Date).ToUniversalTime().ToString('O')
        project              = $ProjectPath
        configuration        = $Configuration
        framework            = $Framework
        source               = $source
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

    $ManifestPath = Get-LocalPublishPath $ManifestPath
    $null = [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($ManifestPath))
    $manifestJson = $manifest | ConvertTo-Json -Depth 6
    $manifestFile = [System.IO.File]::Open(
        $ManifestPath, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($manifestJson + [Environment]::NewLine)
        $manifestFile.Write($bytes, 0, $bytes.Length)
    }
    finally {
        $manifestFile.Dispose()
    }

    Write-Host "Published framework-dependent $RuntimeIdentifier ($Framework) worker to $OutputPath"
    Write-Host "EXE SHA-256: $exeHash"
    Write-Host "DLL SHA-256: $dllHash"
    Write-Host "Runtime prerequisite: $($frameworkNode.name) $($frameworkNode.version) ($($runtimeConfig.runtimeOptions.tfm))"
    Write-Host "Manifest: $ManifestPath"
}
finally {
    Remove-OwnedPublishDirectory $startupDirectory
    if ($CleanUp) {
        Remove-OwnedPublishDirectory $publishDirectory
    }
}
