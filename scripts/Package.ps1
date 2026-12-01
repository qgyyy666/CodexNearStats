<# Build a Windows release, or use -SkipBuild for a binary from Build.ps1.
   -Executable accepts the byte-for-byte verified v1.2.0 release binary. #>
[CmdletBinding()]
param([string]$Destination, [switch]$SkipBuild, [string]$Executable)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'SafePaths.ps1')
Add-Type -AssemblyName System.IO.Compression

$version = '1.2.0'
$verifiedExe = '4ac45b6253421fc3ef51ee065c2ee44f4d35da5ce4cf139a08b015ffab3216b4'
$files = @(
    'CodexNearStats.exe', 'CodexNearStats.exe.config', 'LICENSE', 'README.md',
    'Install.ps1', 'Remove.ps1', 'scripts/SafePaths.ps1', 'scripts/CodexHoverTask.ps1',
    'scripts/Status.ps1', 'vendor/zstd/win-x64/libzstd.dll', 'vendor/zstd/LICENSE',
    'vendor/zstd/NOTICE.txt', 'docs/metrics.md', 'docs/images/hover-light.png',
    'docs/images/turn-trend-dark.png'
)
if (-not $Destination) {
    $Destination = Join-Path $project "dist/CodexNearStats-v$version-windows-x64.zip"
}
$zipPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
if ([IO.Path]::GetExtension($zipPath) -ine '.zip') { throw 'Choose a .zip destination.' }
$outputDir = [IO.Path]::GetDirectoryName($zipPath)
$catalogPath = Join-Path $outputDir 'runtime-hashes.json'
Assert-MonitorTestPath $zipPath
Assert-MonitorTestPath $catalogPath
[void][IO.Directory]::CreateDirectory($outputDir)

function Publish-File([string]$TempPath, [string]$FinalPath, [string]$BackupPath) {
    if ([IO.File]::Exists($FinalPath)) {
        if ($BackupPath) { [IO.File]::Replace($TempPath, $FinalPath, $BackupPath) }
        else { [IO.File]::Replace($TempPath, $FinalPath, [Management.Automation.Language.NullString]::Value) }
    } else {
        [IO.File]::Move($TempPath, $FinalPath)
    }
}

$nonce = [guid]::NewGuid().ToString('N')
$zipTemp = "$zipPath.$nonce.tmp"
$catalogTemp = "$catalogPath.$nonce.tmp"
$tempRoot = $outputDir
$buildDir = $null
$lock = $null
try {
    # Both output files belong to this directory. Serialize publishers and refuse unrelated sidecars.
    $lockPath = Join-Path $outputDir '.codexnearstats-package.lock'
    Assert-MonitorTestPath $lockPath
    $lock = [IO.FileStream]::new($lockPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write,
        [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose)
    if ([IO.File]::Exists($catalogPath)) {
        $previous = Get-Content -LiteralPath $catalogPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $previousKeys = @($previous.PSObject.Properties.Name)
        if (@(Compare-Object $files $previousKeys -CaseSensitive).Count -ne 0) {
            throw 'The destination contains a different runtime-hashes.json. Choose a dedicated output directory.'
        }
    }
    if ($Executable) {
        $binary = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Executable)
    } elseif ($SkipBuild) {
        $binary = Join-Path $project 'CodexNearStats.exe'
    } else {
        $candidate = Join-Path $tempRoot "CodexNearStats-build-$nonce"
        Assert-MonitorTestPath $candidate
        if (Test-Path -LiteralPath $candidate) { throw 'Temporary build directory already exists.' }
        [void][IO.Directory]::CreateDirectory($candidate)
        $buildDir = $candidate
        & (Join-Path $PSScriptRoot 'Build.ps1') -OutDir $buildDir -ScratchDir (Join-Path $buildDir 'compiler') | Out-Null
        $binary = Join-Path $buildDir 'CodexNearStats.exe'
    }
    Assert-MonitorTestPath $binary
    if (-not [IO.File]::Exists($binary)) { throw 'Missing CodexNearStats.exe. Build from source or supply -Executable.' }
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($binary).FileVersion -ne "$version.0") {
        throw 'The executable has a different file version.'
    }
    $encoding = [Text.UTF8Encoding]::new($false)
    # Fixed entry timestamps and manifest formatting keep repeat packaging independent of the source machine.
    $stamp = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
    $rows = [Collections.Generic.List[string]]::new()
    $stream = [IO.File]::Open($zipTemp, 'CreateNew', 'Write', 'None')
    try {
        $archive = [IO.Compression.ZipArchive]::new($stream, 'Create', $true, $encoding)
        try {
            $sha = [Security.Cryptography.SHA256]::Create()
            try {
                foreach ($name in $files) {
                    $source = if ($name -eq 'CodexNearStats.exe') { $binary } else { Join-Path $project $name }
                    Assert-MonitorTestPath $source
                    $inputStream = [IO.File]::Open($source, 'Open', 'Read', 'Read')
                    try {
                        $hash = [BitConverter]::ToString($sha.ComputeHash($inputStream)).Replace('-', '').ToLowerInvariant()
                        if ($name -eq 'CodexNearStats.exe' -and $Executable -and $hash -ne $verifiedExe) {
                            throw 'The supplied executable differs from the verified v1.2.0 binary.'
                        }
                        $rows.Add(('  "{0}": "{1}"' -f $name, $hash))
                        $inputStream.Position = 0
                        $entry = $archive.CreateEntry("CodexNearStats/$name", 'Optimal')
                        $entry.LastWriteTime = $stamp
                        $entryStream = $entry.Open()
                        try { $inputStream.CopyTo($entryStream) } finally { $entryStream.Dispose() }
                    } finally { $inputStream.Dispose() }
                }
            } finally { $sha.Dispose() }
            $lf = [string][char]10
            $catalog = $encoding.GetBytes('{' + $lf + ($rows -join (',' + $lf)) + $lf + '}' + $lf)
            $entry = $archive.CreateEntry('CodexNearStats/runtime-hashes.json', 'Optimal')
            $entry.LastWriteTime = $stamp
            $entryStream = $entry.Open()
            try { $entryStream.Write($catalog, 0, $catalog.Length) } finally { $entryStream.Dispose() }
        } finally { $archive.Dispose() }
    } finally { $stream.Dispose() }
    [IO.File]::WriteAllBytes($catalogTemp, $catalog)
    $oldCatalog = "$catalogPath.$nonce.bak"
    $hadCatalog = [IO.File]::Exists($catalogPath)
    Publish-File $catalogTemp $catalogPath $oldCatalog
    try { Publish-File $zipTemp $zipPath } catch {
        if ($hadCatalog) { Publish-File $oldCatalog $catalogPath }
        else { [IO.File]::Delete($catalogPath) }
        throw
    }
    if ($hadCatalog) { [IO.File]::Delete($oldCatalog) }
    Get-FileHash -LiteralPath $zipPath -Algorithm SHA256
} finally {
    foreach ($partial in @($zipTemp, $catalogTemp)) {
        if ([IO.File]::Exists($partial)) { [IO.File]::Delete($partial) }
    }
    if ($buildDir -and [IO.Directory]::Exists($buildDir)) {
        $checked = [IO.Path]::GetFullPath($buildDir)
        if ([IO.Path]::GetDirectoryName($checked) -ne $tempRoot -or
            [IO.Path]::GetFileName($checked) -ne "CodexNearStats-build-$nonce") { throw 'Unexpected cleanup directory.' }
        Assert-MonitorTestPath $checked
        [IO.Directory]::Delete($checked, $true)
    }
    if ($lock) { $lock.Dispose() }
}
