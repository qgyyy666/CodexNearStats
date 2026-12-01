param([string]$ScratchDir, [string]$ReleaseExe, [switch]$Window = $true)
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'SafePaths.ps1')
if (-not $ScratchDir) { $ScratchDir = [IO.Path]::GetTempPath() }
$parentPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchDir)
do { $run = Join-Path $parentPath ('r-' + [guid]::NewGuid().ToString('N').Substring(0, 12)) } while (Test-Path -LiteralPath $run)
Assert-MonitorTestPath -Path $run
[void][IO.Directory]::CreateDirectory($run)
if ($ReleaseExe) {
    $image = (Get-Item -LiteralPath $ReleaseExe -ErrorAction Stop).FullName
} else {
    $release = Join-Path $run 'release'
    & (Join-Path $PSScriptRoot 'Build.ps1') -OutDir $release -ScratchDir (Join-Path $run 'build')
    $image = Join-Path $release 'CodexNearStats.exe'
}
$stages = [ordered]@{}
function Invoke-ReasoningCheck {
    param([string]$Name, [scriptblock]$Check)
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try {
        & $Check
        $stages[$Name] = [ordered]@{ passed = $true; seconds = [Math]::Round($watch.Elapsed.TotalSeconds, 2) }
    } catch {
        $stages[$Name] = [ordered]@{ passed = $false; seconds = [Math]::Round($watch.Elapsed.TotalSeconds, 2); reason = $_.Exception.Message }
        Write-Warning ($Name + ' failed. ' + $_.Exception.Message)
    }
}

Invoke-ReasoningCheck 'release-protocol-and-restart' {
    & (Join-Path $project 'tests/reasoning/Run.ps1') -ReleaseExe $image -ScratchDir (Join-Path $run 'protocol')
}
Invoke-ReasoningCheck 'agent-attribution' {
    & (Join-Path $project 'tests/reasonagents/Run.ps1') -ScratchDir (Join-Path $run 'agents')
}
Invoke-ReasoningCheck 'detail-binding-and-paging' {
    & (Join-Path $project 'tests/reasonaccess/Run.ps1') -ScratchDir (Join-Path $run 'access')
}
Invoke-ReasoningCheck 'compatibility-ownership-and-indicator' {
    # Legacy Win32 fixture endpoints add long, descriptive filenames below this directory.
    & (Join-Path $PSScriptRoot 'TestCompatibility.ps1') -ScratchDir (Join-Path $run 'c') -ReleaseExe $image -Window:$Window
}
if ($Window) {
    Invoke-ReasoningCheck 'private-detail-window' {
        & python -B (Join-Path $project 'tests/reasondetails/run_details.py') --out (Join-Path $run 'details') --release $image
        if ($LASTEXITCODE -ne 0) { throw 'Private window detail checks failed.' }
    }
}
$failed = @($stages.Keys | Where-Object { -not $stages[$_].passed })
$summary = [ordered]@{
    exeSha256 = (Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash
    privateWindowsRequested = [bool]$Window
    passed = $failed.Count -eq 0
    stages = $stages
}
$report = Join-Path $run 'run-summary.json'
[IO.File]::WriteAllText($report, ($summary | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
Write-Host ('Reasoning test report ' + $report)
if ($failed.Count) { throw ('Failed stages ' + ($failed -join ', ')) }
