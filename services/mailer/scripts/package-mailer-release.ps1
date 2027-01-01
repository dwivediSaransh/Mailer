[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputPath,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Revision,
    [Parameter(Mandatory)][ValidatePattern('^refs/(heads/main|pull/[1-9][0-9]*/merge)$')][string]$SourceRef,
    [Parameter(Mandatory)][ValidatePattern('^[1-9][0-9]*$')][string]$RunId,
    [Parameter(Mandatory)][ValidatePattern('^[1-9][0-9]*$')][string]$RunAttempt,
    [string]$ApiPath,
    [string]$OutboundPath,
    [string]$FeedbackPath,
    [string]$PortalPath,
    [switch]$Verify
)

$ErrorActionPreference = 'Stop'
$repository = 'dwivediSaransh/Mailer'
$output = [IO.Path]::GetFullPath($OutputPath)
$parts = [ordered]@{
    'mailer-api' = @{ Path = $ApiPath; Entry = 'Mailer.Api.exe'; Runtime = 'win-x64' }
    'mailer-outbound-worker' = @{ Path = $OutboundPath; Entry = 'Mailer.Worker.exe'; Runtime = 'win-x64' }
    'mailer-feedback-worker' = @{ Path = $FeedbackPath; Entry = 'Mailer.Feedback.Worker.exe'; Runtime = 'win-x64' }
    'mailer-portal' = @{ Path = $PortalPath; Entry = 'index.html'; Runtime = 'static' }
}

function Assert-PackagePath([string]$Name) {
    $relative = $Name.Replace('\', '/').TrimEnd('/')
    if (-not $relative -or $relative.StartsWith('/') -or $relative.Contains(':') -or
        $relative.Split('/') -contains '..' -or $relative.Split('/') -contains '.') {
        throw "Unsafe package entry: $Name"
    }
    if ($relative -match '(?i)(^|/)([.]env(?:[.][^/]+)?|appsettings[.](development|production|local)[.]json|[^/]+[.](pfx|p12|pem|key))$') {
        throw "Machine configuration or private key file is not portable: $Name"
    }
}

function Get-PayloadPath([string]$Path, [string]$Entry) {
    if (-not $Path -or -not (Test-Path -LiteralPath $Path -PathType Container)) {
        throw "Missing published component containing $Entry."
    }
    $absolute = (Resolve-Path -LiteralPath $Path).ProviderPath
    $sep = [IO.Path]::DirectorySeparatorChar
    if ($absolute -ieq $output -or $absolute.StartsWith($output + $sep, [StringComparison]::OrdinalIgnoreCase) -or
        $output.StartsWith($absolute + $sep, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Package output must be separate from published component directories.'
    }
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($absolute)
    while ($pending.Count -gt 0) {
        $folder = Get-Item -LiteralPath ($pending.Pop()) -Force
        if ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Published component contains a reparse point.' }
        foreach ($item in Get-ChildItem -LiteralPath $folder.FullName -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Published component contains a reparse point.' }
            Assert-PackagePath ([IO.Path]::GetRelativePath($absolute, $item.FullName))
            if ($item.PSIsContainer) { $pending.Push($item.FullName) }
        }
    }
    if (-not [IO.File]::Exists((Join-Path $absolute $Entry))) { throw "Missing component entry point: $Entry" }
    return $absolute
}

function Assert-Archive([string]$Path, [string]$Entry) {
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $entries = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $entryFound = $false
        foreach ($file in $zip.Entries) {
            Assert-PackagePath $file.FullName
            if (-not $entries.Add($file.FullName.Replace('\', '/').TrimEnd('/'))) {
                throw "Duplicate archive member: $($file.FullName)"
            }
            if ($file.FullName -ceq $Entry -and $file.Length -gt 0) { $entryFound = $true }
        }
        if (-not $entryFound) { throw "Archive has no valid root entry point: $Entry" }
    }
    finally { $zip.Dispose() }
}

$bundlePath = Join-Path $output 'release-manifest.json'
if (-not $Verify) {
    if (Test-Path -LiteralPath $output) { throw 'Package output must be new.' }
    foreach ($part in $parts.Values) { $part.Path = Get-PayloadPath $part.Path $part.Entry }
    New-Item -ItemType Directory -Path $output | Out-Null
    $inventory = foreach ($id in $parts.Keys) {
        $part = $parts[$id]
        $directory = Join-Path $output $id
        New-Item -ItemType Directory -Path $directory | Out-Null
        $archive = Join-Path $directory 'runtime.zip'
        [IO.Compression.ZipFile]::CreateFromDirectory($part.Path, $archive)
        $manifest = [ordered]@{
            app = $id; repository = $repository; sourceRef = $SourceRef; revision = $Revision
            runId = $RunId; runAttempt = $RunAttempt; runtime = $part.Runtime; entry = $part.Entry
            archive = 'runtime.zip'; archiveBytes = (Get-Item -LiteralPath $archive).Length
            sha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
        }
        $receipt = Join-Path $directory 'manifest.json'
        $manifest | ConvertTo-Json | Set-Content -LiteralPath $receipt -Encoding utf8
        [ordered]@{ app = $id; manifestSha256 = (Get-FileHash -LiteralPath $receipt).Hash.ToLowerInvariant() }
    }
    [ordered]@{
        schema = 1; repository = $repository; sourceRef = $SourceRef; revision = $Revision
        runId = $RunId; runAttempt = $RunAttempt; components = @($inventory)
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $bundlePath -Encoding utf8
}

$bundle = Get-Content -LiteralPath $bundlePath -Raw | ConvertFrom-Json
if ($bundle.schema -ne 1 -or $bundle.repository -cne $repository -or $bundle.revision -cne $Revision -or
    $bundle.sourceRef -cne $SourceRef -or $bundle.runId -cne $RunId -or $bundle.runAttempt -cne $RunAttempt -or
    @($bundle.components).Count -ne $parts.Count) {
    throw 'Release manifest does not match the expected producer or component count.'
}
$expectedRoot = @('release-manifest.json') + @($parts.Keys)
if (Compare-Object $expectedRoot @(Get-ChildItem -LiteralPath $output -Force -Name)) {
    throw 'Release bundle contains missing or unexpected paths.'
}
foreach ($id in $parts.Keys) {
    $part = $parts[$id]
    $records = @($bundle.components | Where-Object { $_.app -ceq $id })
    $directory = Join-Path $output $id
    $receipt = Join-Path $directory 'manifest.json'
    $archive = Join-Path $directory 'runtime.zip'
    if (Compare-Object @('manifest.json', 'runtime.zip') @(Get-ChildItem -LiteralPath $directory -Force -Name)) {
        throw "Component contains missing or unexpected paths: $id"
    }
    if ($records.Count -ne 1 -or (Get-FileHash -LiteralPath $receipt).Hash -ine $records[0].manifestSha256) {
        throw "Component manifest digest mismatch: $id"
    }
    $manifest = Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json
    if ($manifest.app -cne $id -or $manifest.repository -cne $repository -or $manifest.revision -cne $Revision -or
        $manifest.sourceRef -cne $SourceRef -or $manifest.runId -cne $RunId -or $manifest.runAttempt -cne $RunAttempt -or
        $manifest.runtime -cne $part.Runtime -or $manifest.entry -cne $part.Entry -or $manifest.archive -cne 'runtime.zip' -or
        $manifest.archiveBytes -ne (Get-Item -LiteralPath $archive).Length -or
        $manifest.sha256 -ine (Get-FileHash -LiteralPath $archive).Hash) {
        throw "Component provenance or archive digest mismatch: $id"
    }
    Assert-Archive $archive $part.Entry
}
Write-Output "Verified $($parts.Count) Mailer release components at $Revision."
