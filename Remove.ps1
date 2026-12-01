[CmdletBinding()]
param([switch]$RemoveDiagnostics)

$ErrorActionPreference = 'Stop'
$folder = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
$root = [IO.Path]::GetDirectoryName($folder)
$driveRoot = [IO.Path]::GetFullPath('D:\APP\CodexNearStats')
$userRoot = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Programs\CodexNearStats'))
$leaf = [IO.Path]::GetFileName($folder)
if ($root -notin @($driveRoot, $userRoot) -or $leaf -notmatch '^v1\.2\.0-[a-f0-9]{16}$') {
    throw 'Run Remove.ps1 from the installed version directory reported by Install.ps1.'
}
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run Remove.ps1 in your ordinary, non-elevated PowerShell.'
}

# Check the path to the catalog and safety script before loading either from an installed directory.
function Assert-Unlinked([string]$Path) {
    for ($part = [IO.Path]::GetFullPath($Path); $part; $part = [IO.Path]::GetDirectoryName($part)) {
        $item = Get-Item -LiteralPath $part -Force -ErrorAction SilentlyContinue
        if ($item -and (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.LinkType -eq 'HardLink')) {
            throw 'Removal through linked files or directories is unsupported.'
        }
    }
}

function Remove-EmptyDirectory([string]$Path) {
    Assert-MonitorTestPath $Path
    if ([IO.Directory]::Exists($Path) -and -not @(Get-ChildItem -LiteralPath $Path -Force).Count) {
        [IO.Directory]::Delete($Path, $false)
    }
}

function Remove-CompatibilityLogs([string]$Directory) {
    Assert-MonitorTestPath $Directory
    if (-not [IO.Directory]::Exists($Directory)) { return }
    $area = 'Host|Surface|Thread|SessionLog|TokenFields|Overlay|Interaction|Reasoning'
    $finding = 'Probe|Available|NoComposer|NoContextRing|Ambiguous|ProviderUnavailable|TimedOut|Unverified|LogUnavailable|UnrecognizedFormat|MissingFields|PlacementUnavailable|RenderFailed|InteractionUnavailable|Waiting|SourceChanged|InvalidFields|FocusRisk|HitTestFailed|GeometryMismatch|StyleMismatch|ContextFormat|CompositionFormat|CoverageLimit'
    $result = 'observed|available|recovered|waiting|changed|unavailable'
    $pattern = '\A\{"utc":"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z","codexVersion":"(?:unknown|[0-9]{1,5}(?:\.[0-9]{1,5}){3})","area":"(?:' + $area + ')","finding":"(?:' + $finding + ')","result":"(?:' + $result + ')"\}\z'
    foreach ($name in @('compatibility.jsonl', 'compatibility.previous.jsonl')) {
        $path = Join-Path $Directory $name
        Assert-MonitorTestPath $path
        if (-not [IO.File]::Exists($path) -or (Get-Item -LiteralPath $path).Length -gt 32768) { continue }
        $valid = $true
        foreach ($line in [IO.File]::ReadAllLines($path)) {
            if ($line -cnotmatch $pattern) { $valid = $false; break }
        }
        if ($valid) { Remove-Item -LiteralPath $path -Force }
    }
    Remove-EmptyDirectory $Directory
}

$lock = [Threading.Mutex]::new($false, ('Global\CodexNearStats.Install.' + $identity.User.Value))
$acquired = $false
try {
    try { $acquired = $lock.WaitOne(30000) } catch [Threading.AbandonedMutexException] { $acquired = $true }
    if (-not $acquired) { throw 'Another CodexNearStats install or removal is in progress.' }
    $catalogName = 'runtime-hashes.json'
    $catalog = Join-Path $folder $catalogName
    Assert-Unlinked $catalog
    $catalogHash = (Get-FileHash -LiteralPath $catalog -Algorithm SHA256).Hash
    if (-not $leaf.EndsWith('-' + $catalogHash.Substring(0, 16), [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The release catalog has changed since installation.'
    }
    $manifest = Get-Content -LiteralPath $catalog -Raw -Encoding UTF8 | ConvertFrom-Json
    $files = @($manifest.PSObject.Properties.Name)
    # Only simple relative names in the fingerprinted catalog can be removed.
    foreach ($name in $files) {
        if ($name -cnotmatch '\A(?:[A-Za-z0-9_-][A-Za-z0-9_.-]*/)*[A-Za-z0-9_-][A-Za-z0-9_.-]*\z' -or $name -ieq $catalogName -or
            $manifest.PSObject.Properties[$name].Value -notmatch '^[a-f0-9]{64}$') { throw 'Invalid catalog entry.' }
        Assert-Unlinked (Join-Path $folder $name)
    }
    foreach ($name in @('scripts/SafePaths.ps1', 'scripts/CodexHoverTask.ps1')) {
        if ($name -cnotin $files -or (Get-FileHash -LiteralPath (Join-Path $folder $name) -Algorithm SHA256).Hash -ine $manifest.PSObject.Properties[$name].Value) {
            throw "The installed management script changed: $name."
        }
    }
    . (Join-Path $folder 'scripts/SafePaths.ps1')
    Assert-MonitorTestPath $folder
    $taskScript = Join-Path $folder 'scripts/CodexHoverTask.ps1'
    $ownExe = Join-Path $folder 'CodexNearStats.exe'
    try { $task = & $taskScript -Action Status } catch {
        if ($_.Exception.Message -ne 'The task name is occupied by a different definition. It was left untouched.') { throw }
        $task = [pscustomobject]@{Registered = $false; Occupied = $true}
    }
    $sharedInUse = $false
    if ($RemoveDiagnostics -and $root -ieq $driveRoot) {
        if ($task.Occupied) { $sharedInUse = $true }
        elseif ($task.Registered -and $task.Executable -ine $ownExe) {
            $sharedInUse = [IO.Path]::GetDirectoryName([IO.Path]::GetDirectoryName($task.Executable)) -ieq $driveRoot
        }
    }
    if ($task.Registered -and $task.Executable -ieq $ownExe) { [void](& $taskScript -Action Uninstall) }
    $sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $running = @(Get-Process -Name CodexNearStats -ErrorAction SilentlyContinue)
    $own = @($running | Where-Object { $_.SessionId -eq $sessionId -and $_.Path -ieq $ownExe })
    if ($own.Count -gt 0) {
        if (@($running | Where-Object { $_.SessionId -eq $sessionId -and $_.Path -ine $ownExe }).Count -gt 0 -or
            (Get-FileHash -LiteralPath $ownExe -Algorithm SHA256).Hash -ine $manifest.'CodexNearStats.exe') {
            throw 'Close the running helper from this directory before removing it.'
        }
        $stopping = Start-Process -FilePath $ownExe -ArgumentList '--stop' -WindowStyle Hidden -PassThru
        if (-not $stopping.WaitForExit(4000) -or $stopping.ExitCode -ne 0) { throw 'Could not signal the installed helper.' }
        foreach ($helper in $own) { if (-not $helper.WaitForExit(7000)) { throw 'The installed helper did not exit.' } }
    }
    if ($RemoveDiagnostics) {
        if ($root -ieq $driveRoot) {
            foreach ($helper in $running) {
                if ($helper.Path -and $helper.Path -ine $ownExe -and [IO.Path]::GetDirectoryName([IO.Path]::GetDirectoryName($helper.Path)) -ieq $driveRoot) {
                    $sharedInUse = $true
                }
            }
            if ($sharedInUse) { Write-Warning 'Another installation may use the shared diagnostics directory. Its logs were retained.' }
            else { Remove-CompatibilityLogs (Join-Path $root 'diagnostics') }
        } else {
            Remove-CompatibilityLogs (Join-Path $folder 'diagnostics')
        }
    }
    $retained = @()
    foreach ($name in $files) {
        $path = Join-Path $folder $name
        Assert-MonitorTestPath $path
        if (-not [IO.File]::Exists($path)) { continue }
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ine $manifest.PSObject.Properties[$name].Value) {
            $retained += $name
            continue
        }
        Remove-Item -LiteralPath $path -Force
    }
    Assert-MonitorTestPath $catalog
    if ((Get-FileHash -LiteralPath $catalog -Algorithm SHA256).Hash -ieq $catalogHash) { Remove-Item -LiteralPath $catalog -Force }
    foreach ($relative in @('docs/images', 'docs', 'scripts', 'vendor/zstd/win-x64', 'vendor/zstd', 'vendor')) {
        Remove-EmptyDirectory (Join-Path $folder $relative)
    }
    Remove-EmptyDirectory $folder
    Remove-EmptyDirectory $root
    [pscustomobject]@{RemovedFrom = $folder; RetainedModifiedFiles = $retained}
} finally {
    if ($acquired) { $lock.ReleaseMutex() }
    $lock.Dispose()
}
