param([string]$ScratchDir)
$ErrorActionPreference='Stop'
$project=Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'SafePaths.ps1')
if(-not $ScratchDir){$ScratchDir=Join-Path ([IO.Path]::GetTempPath()) ('CodexNearTests-'+[guid]::NewGuid().ToString('N'))}
$scratch=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchDir)
Assert-MonitorTestPath -Path $scratch
[void][IO.Directory]::CreateDirectory($scratch)
$framework=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319';$csc=Join-Path $framework 'csc.exe'
$importer=Join-Path $scratch 'ImportSystemUia.exe'
& $csc /nologo /langversion:5 /platform:x64 /target:exe ("/out:"+$importer) (Join-Path $PSScriptRoot 'ImportSystemUia.cs');if($LASTEXITCODE -ne 0){throw 'Compiler failed.'}
Push-Location -LiteralPath $scratch
try {
    & $importer;if($LASTEXITCODE -ne 0){throw 'Import failed.'}
    $sources=@(Get-ChildItem -LiteralPath (Join-Path $project 'src') -Recurse -File -Filter '*.cs' | Sort-Object FullName | ForEach-Object FullName)
    $refs=@('System','System.Core','System.Drawing','System.Web.Extensions','System.Windows.Forms','System.Security','System.Xml','System.Numerics') | ForEach-Object { '/r:'+(Join-Path $framework ($_+'.dll')) }
    $exe=Join-Path $scratch 'LocalCheck.exe'
    & $csc /nologo /langversion:5 /platform:x64 /target:exe /codepage:65001 /utf8output /warnaserror+ '/main:HostChecks' ("/out:"+$exe) ("/link:"+(Join-Path $scratch 'WindowsUia.dll')) @refs @sources (Join-Path $project 'tests/HostChecks.cs')
    if($LASTEXITCODE -ne 0){throw 'Tests did not compile.'}
    Copy-Item -LiteralPath (Join-Path $project 'CodexNearStats.exe.config') -Destination ($exe+'.config') -Force
    & $exe;if($LASTEXITCODE -ne 0){throw 'Integration tests failed.'}
} finally { Pop-Location }
