param([string]$ScratchDir,[switch]$Window)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'SafePaths.ps1')
$project=Split-Path -Parent $PSScriptRoot
if(-not $ScratchDir){$ScratchDir=Join-Path ([IO.Path]::GetTempPath()) ('NearComponentTests-'+[guid]::NewGuid().ToString('N'))}
$scratch=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchDir)
Assert-MonitorTestPath -Path $scratch
[void][IO.Directory]::CreateDirectory($scratch)
$code=Join-Path $project 'src/nearby'
$csc=Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$ledger=@('LedgerSource','LedgerRecords','LedgerTail','ViewLedger','HostIdentity') | ForEach-Object {Join-Path $code ($_+'.cs')}
$ledgerExe=Join-Path $scratch 'LedgerChecks.exe'
& $csc /nologo /langversion:5 /platform:x64 /optimize+ /warnaserror+ /define:LEDGER_TESTS /codepage:65001 ("/win32manifest:"+(Join-Path $project 'src/host/app.manifest')) ("/out:"+$ledgerExe) @ledger (Join-Path $project 'tests/ledger/LedgerChecks.cs')
if($LASTEXITCODE -ne 0){throw 'View ledger tests did not compile.'}
Copy-Item -LiteralPath (Join-Path $project 'CodexNearStats.exe.config') -Destination ($ledgerExe+'.config') -Force
Push-Location -LiteralPath $scratch
try {& $ledgerExe;if($LASTEXITCODE -ne 0){throw 'View ledger regressions.'}} finally {Pop-Location}
$catalogExe=Join-Path $scratch 'CatalogCheck.exe'
$catalogSources=@(Get-ChildItem -LiteralPath $code -Filter 'Catalog*.cs' -File | ForEach-Object FullName)
$catalogSources+=@(Join-Path $code 'LocalTitleCatalog.cs')
& $csc /nologo /langversion:5 /platform:x64 /optimize+ /warnaserror+ /codepage:65001 /r:System.Web.Extensions.dll ("/out:"+$catalogExe) @catalogSources (Join-Path $project 'tests/catalog/CatalogCheck.cs')
if($LASTEXITCODE -ne 0){throw 'Catalog tests did not compile.'}
Copy-Item -LiteralPath (Join-Path $project 'CodexNearStats.exe.config') -Destination ($catalogExe+'.config') -Force
Copy-Item -LiteralPath (Join-Path $project 'tests/catalog/test_catalog.py') -Destination $scratch -Force
& python -B (Join-Path $scratch 'test_catalog.py');if($LASTEXITCODE -ne 0){throw 'Catalog checks failed.'}
if($Window){
    $fixture=Join-Path $scratch 'window';$inputs=Join-Path $fixture 'tests'
    [void][IO.Directory]::CreateDirectory($inputs)
    foreach($name in @('NearbyIndicator','IndicatorWindows','IndicatorGeometry','IndicatorArt')){Copy-Item -LiteralPath (Join-Path $code ($name+'.cs')) -Destination $fixture -Force}
    Copy-Item -LiteralPath (Join-Path $project 'tests/indicator/IndicatorProbe.cs'),(Join-Path $project 'tests/indicator/run_probe.py') -Destination $inputs -Force
    & python -B (Join-Path $inputs 'run_probe.py');if($LASTEXITCODE -ne 0){throw 'Private desktop indicator checks failed.'}
}
