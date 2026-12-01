param([string]$ScratchDir, [string]$ReleaseExe)
$ErrorActionPreference = 'Stop'
$project = (Get-Item -LiteralPath $PSScriptRoot).Parent.Parent.FullName
. (Join-Path $project 'scripts/SafePaths.ps1')
if (-not $ReleaseExe) { $ReleaseExe = Join-Path $project 'CodexNearStats.exe' }
$image = (Get-Item -LiteralPath $ReleaseExe -ErrorAction Stop).FullName
if (-not $ScratchDir) { $ScratchDir = [IO.Path]::GetTempPath() }
$parentPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchDir)
do { $run = Join-Path $parentPath ('p-' + [guid]::NewGuid().ToString('N').Substring(0, 12)) } while (Test-Path -LiteralPath $run)
Assert-MonitorTestPath -Path $run
[void][IO.Directory]::CreateDirectory($run)
$checked = Join-Path $run 'CodexNearStats.exe'
Copy-Item -LiteralPath $image -Destination $checked
$expected = (Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash
if ((Get-FileHash -LiteralPath $checked -Algorithm SHA256).Hash -ne $expected) { throw 'Staged executable differs from supplied release.' }
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$test = Join-Path $run 'ReasoningChecks.exe'
$sources = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' -File | Sort-Object Name | ForEach-Object FullName)
& $compiler /nologo /langversion:5 /target:exe /platform:x64 /optimize+ /warn:4 /warnaserror+ /codepage:65001 /utf8output /r:System.Web.Extensions.dll ("/r:" + $checked) ("/out:" + $test) @sources
if ($LASTEXITCODE -ne 0) { throw 'Reasoning release checks did not compile against the supplied executable.' }
Copy-Item -LiteralPath (Join-Path $project 'CodexNearStats.exe.config') -Destination ($test + '.config')
& $test $run
if ($LASTEXITCODE -ne 0) { throw ("Reasoning release assertions failed. See " + (Join-Path $run 'reasoning-checks.json')) }
