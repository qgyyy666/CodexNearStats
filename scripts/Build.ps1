param([string]$OutDir=(Split-Path -Parent $PSScriptRoot),[string]$ScratchDir)
$ErrorActionPreference='Stop'
$project=Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'SafePaths.ps1')
$outputPath=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir)
Assert-MonitorTestPath -Path $outputPath
if(-not $ScratchDir){$ScratchDir=Join-Path ([IO.Path]::GetTempPath()) ('CodexNearBuild-'+[guid]::NewGuid().ToString('N'))}
$scratch=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchDir)
Assert-MonitorTestPath -Path $scratch
[void][IO.Directory]::CreateDirectory($scratch);[void][IO.Directory]::CreateDirectory($outputPath)
$framework=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc=Join-Path $framework 'csc.exe'
$importer=Join-Path $scratch 'ImportSystemUia.exe'
& $csc /nologo /langversion:5 /platform:x64 /target:exe ("/out:"+$importer) (Join-Path $PSScriptRoot 'ImportSystemUia.cs')
if($LASTEXITCODE -ne 0){throw 'System UI Automation import tool compilation failed.'}
Push-Location -LiteralPath $scratch
try { & $importer; if($LASTEXITCODE -ne 0){throw 'System UI Automation type library import failed.'} } finally { Pop-Location }
$exe=Join-Path $outputPath 'CodexNearStats.exe';Assert-MonitorTestPath -Path $exe
$sources=@(Get-ChildItem -LiteralPath (Join-Path $project 'src') -Recurse -File -Filter '*.cs' | Sort-Object FullName | ForEach-Object FullName)
$refs=@('System','System.Core','System.Drawing','System.Web.Extensions','System.Windows.Forms','System.Security','System.Xml','System.Numerics') | ForEach-Object { '/r:'+(Join-Path $framework ($_+'.dll')) }
& $csc /nologo /noconfig /nostdlib+ /langversion:5 /platform:x64 /target:winexe /optimize+ /warn:4 /warnaserror+ /codepage:65001 /utf8output '/main:DesktopMonitor.Nearby.Program' ("/out:"+$exe) ("/r:"+(Join-Path $framework 'mscorlib.dll')) ("/link:"+(Join-Path $scratch 'WindowsUia.dll')) ("/win32manifest:"+(Join-Path $project 'src/host/app.manifest')) ("/win32icon:"+(Join-Path $project 'assets/monitor.ico')) @refs @sources
if($LASTEXITCODE -ne 0){throw 'The nearby indicator build failed.'}
if($outputPath.TrimEnd('\') -ne $project.TrimEnd('\')){
    Copy-Item -LiteralPath (Join-Path $project 'CodexNearStats.exe.config'),(Join-Path $project 'vendor') -Destination $outputPath -Recurse -Force
}
Get-FileHash -LiteralPath $exe -Algorithm SHA256
