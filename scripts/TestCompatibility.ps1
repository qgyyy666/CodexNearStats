param([string]$ScratchDir,[switch]$Window,[string]$ReleaseExe)
$ErrorActionPreference='Stop'
$project=Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'SafePaths.ps1')
if(-not $ScratchDir){$ScratchDir=Join-Path ([IO.Path]::GetTempPath()) ('CodexCompat-'+[guid]::NewGuid().ToString('N'))}
$scratch=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchDir)
Assert-MonitorTestPath -Path $scratch
[void][IO.Directory]::CreateDirectory($scratch)
& (Join-Path $PSScriptRoot 'Test.ps1') -ScratchDir (Join-Path $scratch 'host')
& (Join-Path $project 'tests/surface/TestSurface.ps1') -ScratchDir (Join-Path $scratch 'surface')
& (Join-Path $project 'tests/usagecompat/Run.ps1') -ScratchDir (Join-Path $scratch 'usage')
& (Join-Path $project 'tests/diagnostics/RunChecks.ps1') -ScratchDir (Join-Path $scratch 'journal')
& (Join-Path $PSScriptRoot 'TestComponents.ps1') -ScratchDir (Join-Path $scratch 'components') -Window:$Window
if(-not $ReleaseExe){$ReleaseExe=Join-Path $project 'CodexNearStats.exe'}
$options=@('--exe',$ReleaseExe,'--scratch',(Join-Path $scratch 'acceptance'))
if(-not $Window){$options+=@('--only','recorded')}
& python -B (Join-Path $project 'tests/acceptance/run_acceptance.py') @options
if($LASTEXITCODE -ne 0){throw 'Compatibility acceptance failed.'}
