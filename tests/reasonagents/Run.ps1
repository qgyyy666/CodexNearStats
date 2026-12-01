param([string]$ScratchDir)
$ErrorActionPreference = 'Stop'
$project = (Get-Item -LiteralPath $PSScriptRoot).Parent.Parent.FullName
. (Join-Path $project 'scripts/SafePaths.ps1')
if (!$ScratchDir) { $ScratchDir = Join-Path ([IO.Path]::GetTempPath()) ('NearStats-ReasoningFamily-' + [guid]::NewGuid().ToString('N')) }
$scratch = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchDir)
Assert-MonitorTestPath -Path $scratch
[void][IO.Directory]::CreateDirectory($scratch)
$exe = Join-Path $scratch 'AgentReasoningChecks.exe'
Assert-MonitorTestPath -Path $exe
$src = @(Get-ChildItem -LiteralPath (Join-Path $project 'src/core') -Filter '*.cs' -File | ForEach-Object FullName)
$src += Join-Path $PSScriptRoot 'AgentReasoningChecks.cs'
$csc = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
& $csc /nologo /langversion:5 /target:exe /platform:x64 /optimize+ /warnaserror+ /codepage:65001 /utf8output /r:System.Web.Extensions.dll ("/out:" + $exe) @src
if ($LASTEXITCODE -ne 0) { throw 'Family checks did not compile.' }
& $exe $scratch
if ($LASTEXITCODE -ne 0) { throw 'Family checks failed.' }
