[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'scripts/SafePaths.ps1')
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run Install.ps1 in your ordinary, non-elevated PowerShell.'
}
$driveRoot = [IO.Path]::GetFullPath('D:\APP\CodexNearStats')
$userRoot = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Programs\CodexNearStats'))
$files = @(
    'CodexNearStats.exe', 'CodexNearStats.exe.config', 'LICENSE', 'README.md',
    'Install.ps1', 'Remove.ps1', 'scripts/SafePaths.ps1', 'scripts/CodexHoverTask.ps1',
    'scripts/Status.ps1', 'vendor/zstd/win-x64/libzstd.dll', 'vendor/zstd/LICENSE',
    'vendor/zstd/NOTICE.txt', 'docs/metrics.md', 'docs/images/hover-light.png',
    'docs/images/turn-trend-dark.png'
)
$catalogName = 'runtime-hashes.json'
$catalog = Join-Path $PSScriptRoot $catalogName
Assert-MonitorTestPath $catalog
if (-not [IO.File]::Exists($catalog)) { throw 'Extract the complete Windows release ZIP before installing.' }
$data = Get-Content -Raw -Encoding UTF8 -LiteralPath $catalog | ConvertFrom-Json
if (@(Compare-Object $files @($data.PSObject.Properties.Name) -CaseSensitive).Count -ne 0) {
    throw 'Unexpected or missing files in the release catalog.'
}
$hashes = [ordered]@{}
foreach ($name in $files) {
    $value = $data.PSObject.Properties[$name].Value
    if ($value -isnot [string] -or $value -notmatch '^[a-f0-9]{64}$') { throw "Invalid fingerprint for $name." }
    $hashes[$name] = $value
}
$hashes[$catalogName] = (Get-FileHash -LiteralPath $catalog -Algorithm SHA256).Hash
$versionDir = 'v1.2.0-' + $hashes[$catalogName].Substring(0, 16).ToLowerInvariant()

function Confirm-ReleaseFiles([string]$Directory) {
    foreach ($name in $hashes.Keys) {
        $item = Join-Path $Directory $name
        Assert-MonitorTestPath $item
        if (-not [IO.File]::Exists($item) -or (Get-FileHash -LiteralPath $item -Algorithm SHA256).Hash -ine $hashes[$name]) {
            throw "Release fingerprint mismatch for $item."
        }
    }
}

function Get-PriorRoot([string]$ExecutablePath) {
    if (-not $ExecutablePath -or $ExecutablePath -ine [IO.Path]::GetFullPath($ExecutablePath)) {
        throw 'The existing task uses an unrecognized executable path.'
    }
    $directory = [IO.Path]::GetDirectoryName($ExecutablePath)
    $parent = [IO.Path]::GetDirectoryName($directory)
    $leaf = [IO.Path]::GetFileName($directory)
    $public = $leaf -match '^v\d+\.\d+\.\d+-[a-f0-9]{16}$'
    if ($parent -notin @($driveRoot, $userRoot) -or [IO.Path]::GetFileName($ExecutablePath) -ine 'CodexNearStats.exe' -or
        (-not $public -and $leaf -notmatch '^1\.[012]-[a-f0-9]{12}$')) {
        throw 'The existing task points outside a recognized CodexNearStats installation.'
    }
    $metadata = Join-Path $directory $catalogName
    Assert-MonitorTestPath $metadata
    Assert-MonitorTestPath $ExecutablePath
    $priorCatalog = Get-Content -LiteralPath $metadata -Raw -Encoding UTF8 | ConvertFrom-Json
    $exeHash = (Get-FileHash -LiteralPath $ExecutablePath -Algorithm SHA256).Hash
    $folderHash = if ($public) { (Get-FileHash -LiteralPath $metadata -Algorithm SHA256).Hash.Substring(0, 16) }
                  else { $exeHash.Substring(0, 12) }
    if ($exeHash -ine $priorCatalog.'CodexNearStats.exe' -or -not $leaf.EndsWith('-' + $folderHash, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The existing installation no longer matches its fingerprint.'
    }
    return $parent
}

function Test-ExistingInstall([string]$RootPath) {
    if (-not [IO.Directory]::Exists($RootPath)) { return $false }
    Assert-MonitorTestPath $RootPath
    foreach ($child in (Get-ChildItem -LiteralPath $RootPath -Directory -ErrorAction SilentlyContinue)) {
        if ($child.Name -notmatch '^(v\d+\.\d+\.\d+-[a-f0-9]{16}|1\.[012]-[a-f0-9]{12})$') { continue }
        try {
            if ((Get-PriorRoot (Join-Path $child.FullName 'CodexNearStats.exe')) -ieq $RootPath) { return $true }
        } catch { continue }
    }
    return $false
}

function Install-ReleaseFiles([string]$Directory) {
    Assert-MonitorTestPath $Directory
    if ([IO.Directory]::Exists($Directory)) { Confirm-ReleaseFiles $Directory; return }
    $parent = [IO.Path]::GetDirectoryName($Directory)
    [void][IO.Directory]::CreateDirectory($parent)
    $stage = Join-Path $parent ('.install-' + [guid]::NewGuid().ToString('N'))
    Assert-MonitorTestPath $stage
    if (Test-Path -LiteralPath $stage) { throw 'Installation staging directory already exists.' }
    [void][IO.Directory]::CreateDirectory($stage)
    try {
        foreach ($name in $hashes.Keys) {
            $target = Join-Path $stage $name
            Assert-MonitorTestPath $target
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            [IO.File]::Copy((Join-Path $PSScriptRoot $name), $target, $false)
        }
        Confirm-ReleaseFiles $stage
        [IO.Directory]::Move($stage, $Directory)
    } finally {
        if ([IO.Directory]::Exists($stage)) {
            $checked = [IO.Path]::GetFullPath($stage)
            if ([IO.Path]::GetDirectoryName($checked) -ine $parent -or [IO.Path]::GetFileName($checked) -notmatch '^\.install-[a-f0-9]{32}$') {
                throw 'Unexpected staging directory.'
            }
            Assert-MonitorTestPath $checked
            [IO.Directory]::Delete($checked, $true)
        }
    }
}

function Get-SessionHelpers {
    $sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
    Get-Process -Name CodexNearStats -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $sessionId }
}

function Stop-VerifiedHelper([string]$Path) {
    $running = @(Get-SessionHelpers)
    if (-not @($running | Where-Object { $_.Path -ieq $Path }).Count) { return }
    # The graceful stop event is shared inside this session. Never signal an unrelated helper.
    if (@($running | Where-Object { $_.Path -ine $Path }).Count) { throw 'Another helper path is active in this session.' }
    $stop = Start-Process -FilePath $Path -ArgumentList '--stop' -WindowStyle Hidden -PassThru
    if (-not $stop.WaitForExit(4000) -or $stop.ExitCode -ne 0) { throw 'Could not signal the previous helper to stop.' }
    foreach ($helper in $running) {
        if (-not $helper.WaitForExit(7000)) { throw 'The previous helper did not exit.' }
    }
}

Confirm-ReleaseFiles $PSScriptRoot
$taskScript = Join-Path $PSScriptRoot 'scripts/CodexHoverTask.ps1'
$lock = [Threading.Mutex]::new($false, ('Global\CodexNearStats.Install.' + $identity.User.Value))
$acquired = $false
try {
    try { $acquired = $lock.WaitOne(30000) } catch [Threading.AbandonedMutexException] { $acquired = $true }
    if (-not $acquired) { throw 'Another CodexNearStats install or removal is in progress.' }
    $prior = & $taskScript -Action Status
    $priorPath = $null
    if ($prior.Registered) {
        $priorPath = $prior.Executable
        $root = Get-PriorRoot $priorPath
    } else {
        $drive = [IO.DriveInfo]::new('D')
        $useDrive = $drive.IsReady -and $drive.DriveType -in @([IO.DriveType]::Fixed, [IO.DriveType]::Removable, [IO.DriveType]::Ram)
        $existingUserCopy = [IO.Directory]::Exists((Join-Path $userRoot $versionDir))
        if ($useDrive -and -not $existingUserCopy -and (Test-ExistingInstall $userRoot)) {
            $existingUserCopy = -not (Test-ExistingInstall $driveRoot)
        }
        $root = if ($useDrive -and -not $existingUserCopy) { $driveRoot } else { $userRoot }
    }
    $dest = Join-Path $root $versionDir
    $exe = Join-Path $dest 'CodexNearStats.exe'
    [void](& $taskScript -Action Validate -HelperExe $exe)
    try {
        Install-ReleaseFiles $dest
    } catch [UnauthorizedAccessException] {
        if ($prior.Registered -or $root -ine $driveRoot -or [IO.Directory]::Exists($dest)) { throw }
        $root = $userRoot
        $dest = Join-Path $root $versionDir
        $exe = Join-Path $dest 'CodexNearStats.exe'
        [void](& $taskScript -Action Validate -HelperExe $exe)
        Install-ReleaseFiles $dest
    }
    $sourceExe = Join-Path $PSScriptRoot 'CodexNearStats.exe'
    $running = @(Get-SessionHelpers)
    if (@($running | Where-Object { $_.Path -notin @($exe, $priorPath, $sourceExe) -or -not $_.Path }).Count) {
        throw 'A different CodexNearStats process is active. Close that helper before installing.'
    }
    $beforeHandoff = & $taskScript -Action Status
    if ($beforeHandoff.Registered -ne $prior.Registered -or $beforeHandoff.Executable -ine $priorPath -or $beforeHandoff.Enabled -ne $prior.Enabled) {
        throw 'The activation task changed while preparing the installation.'
    }
    $disabledDefinition = $null
    if ($prior.Registered -and -not $prior.Enabled) {
        # Preserve an intentionally disabled registration on rollback without starting its helper.
        $scheduler = New-Object -ComObject 'Schedule.Service'
        $scheduler.Connect()
        $taskFolder = $scheduler.GetFolder('\')
        $oldTask = $taskFolder.GetTask($prior.TaskName)
        $disabledDefinition = $oldTask.Definition
        if ($oldTask.Enabled -or $disabledDefinition.RegistrationInfo.Source -ne 'CodexNearStats.WindowsActivation.v1' -or
            $disabledDefinition.Actions.Count -ne 1 -or $disabledDefinition.Actions.Item(1).Path -ine $priorPath) {
            throw 'The disabled activation task changed while preparing the installation.'
        }
        $disabledDefinition.Settings.Enabled = $false
    }
    $portableWasRunning = $sourceExe -ine $exe -and $sourceExe -ine $priorPath -and @($running | Where-Object { $_.Path -ieq $sourceExe }).Count -gt 0
    $priorWasRunning = $priorPath -and @($running | Where-Object { $_.Path -ieq $priorPath }).Count -gt 0
    try {
        if ($portableWasRunning) { Stop-VerifiedHelper $sourceExe }
        if ($priorPath -and $priorPath -ine $exe) { Stop-VerifiedHelper $priorPath }
        $handoff = & $taskScript -Action Install -HelperExe $exe
        if (-not $handoff.Registered -or -not $handoff.Enabled -or $handoff.Executable -ine $exe) {
            throw 'The activation task did not switch to the requested version.'
        }
        if ($handoff.Bootstrap -ne 'Codex not running in this session') {
            $timer = [Diagnostics.Stopwatch]::StartNew()
            do {
                $newRunning = @(Get-SessionHelpers | Where-Object { $_.Path -ieq $exe })
                $ready = $newRunning.Count -eq 1 -and (& (Join-Path $dest 'scripts/Status.ps1')).Running
                if ($ready) { break }
                Start-Sleep -Milliseconds 160
            } while ($timer.ElapsedMilliseconds -lt 12000)
            if (-not $ready) { throw 'The installed helper did not become ready.' }
        }
        $handoff
    } catch {
        $failure = $_
        $current = & $taskScript -Action Status
        $ours = $current.Registered -and $current.Executable -ieq $exe
        if ($ours -and ($priorPath -ine $exe -or $disabledDefinition)) {
            if ($priorPath -ine $exe -or -not $priorWasRunning) { Stop-VerifiedHelper $exe }
            if (-not $prior.Registered) { [void](& $taskScript -Action Uninstall) }
        }
        if ($ours -and $disabledDefinition) {
            [void]$taskFolder.RegisterTaskDefinition($prior.TaskName, $disabledDefinition, 4, $identity.User.Value, $null, 3, $null)
            if ($priorWasRunning -and -not @(Get-SessionHelpers).Count) { Start-Process -FilePath $priorPath -WindowStyle Hidden }
        } elseif ($priorPath -and $priorPath -ine $exe -and $prior.Enabled -and
            ($ours -or ($priorWasRunning -and $current.Registered -and $current.Executable -ieq $priorPath))) {
            [void](& $taskScript -Action Install -HelperExe $priorPath)
        }
        if ($portableWasRunning -and -not @(Get-SessionHelpers).Count) {
            Start-Process -FilePath $sourceExe -WindowStyle Hidden
        }
        throw $failure
    }
    [pscustomobject]@{InstalledDirectory = $dest; Executable = $exe; SHA256 = $hashes['CodexNearStats.exe']}
} finally {
    if ($acquired) { $lock.ReleaseMutex() }
    $lock.Dispose()
}
