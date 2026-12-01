param([string]$ScratchDir)
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $project 'scripts/SafePaths.ps1')
if (-not $ScratchDir) { $ScratchDir = [IO.Path]::GetTempPath() }
$scratch = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchDir)
do { $run = Join-Path $scratch ('j-' + [guid]::NewGuid().ToString('N').Substring(0, 12)) } while (Test-Path -LiteralPath $run)
Assert-MonitorTestPath -Path $run
[void][IO.Directory]::CreateDirectory($run)
$fixtures = Join-Path $run 'journal-fixtures'
$leaf = Join-Path $fixtures 'junction-leaf'
$target = Join-Path $fixtures 'link-target'
$endpoint = Join-Path $fixtures 'junction-file/diagnostics'
foreach ($path in @($leaf, $target, $endpoint)) { [void][IO.Directory]::CreateDirectory($path) }
[void](New-Item -ItemType Junction -Path (Join-Path $leaf 'diagnostics') -Target $target)
[void](New-Item -ItemType Junction -Path (Join-Path $fixtures 'junction-parent') -Target $target)
[void](New-Item -ItemType Junction -Path (Join-Path $endpoint 'compatibility.jsonl') -Target $target)
$csc = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$program = Join-Path $run 'JournalChecks.exe'
& $csc /nologo /langversion:5 /platform:x64 /optimize+ /warn:4 /warnaserror+ /define:JOURNAL_TESTS /codepage:65001 /utf8output /r:System.Web.Extensions.dll ("/out:" + $program) (Join-Path $project 'src/host/CompatibilityJournal.cs') (Join-Path $PSScriptRoot 'JournalChecks.cs')
if ($LASTEXITCODE -ne 0) { throw 'Journal checks did not compile.' }
& $program
if ($LASTEXITCODE -ne 0) { throw 'Journal checks failed.' }
