param([string]$ScratchDir)
$ErrorActionPreference = 'Stop'
$project = (Get-Item -LiteralPath $PSScriptRoot).Parent.Parent.FullName
. (Join-Path $project 'scripts/SafePaths.ps1')
if (!$ScratchDir) { $ScratchDir = Join-Path ([IO.Path]::GetTempPath()) ('UsageCompatibility-' + [guid]::NewGuid().ToString('N')) }
$scratch = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchDir)
Assert-MonitorTestPath -Path $scratch
[void][IO.Directory]::CreateDirectory($scratch)
$exe = Join-Path $scratch 'UsageCompatibilityChecks.exe'
Assert-MonitorTestPath -Path $exe
$sources = @(Get-ChildItem -LiteralPath (Join-Path $project 'src/core') -File -Filter '*.cs' | ForEach-Object FullName)
$sources += Join-Path $PSScriptRoot 'UsageCompatibilityChecks.cs'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
& $compiler /nologo /langversion:5 /target:exe /platform:x64 /optimize+ /warnaserror+ /codepage:65001 /utf8output /r:System.Web.Extensions.dll ("/out:" + $exe) @sources
if ($LASTEXITCODE -ne 0) { throw 'Could not compile the usage compatibility checks.' }
& $exe $scratch
if ($LASTEXITCODE -ne 0) { throw 'Usage compatibility checks failed.' }
