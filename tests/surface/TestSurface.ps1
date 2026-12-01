param([string]$ScratchDir)
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $project 'scripts/SafePaths.ps1')
if (-not $ScratchDir) {
    $ScratchDir = Join-Path ([IO.Path]::GetTempPath()) ('NearSurfaceTests-' + [guid]::NewGuid().ToString('N'))
}
$scratch = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchDir)
Assert-MonitorTestPath -Path $scratch
[void][IO.Directory]::CreateDirectory($scratch)
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$csc = Join-Path $framework 'csc.exe'
$importer = Join-Path $scratch 'ImportSystemUia.exe'
& $csc /nologo /langversion:5 /platform:x64 /target:exe ("/out:" + $importer) (Join-Path $project 'scripts/ImportSystemUia.cs')
if ($LASTEXITCODE -ne 0) { throw 'System UIA import tool compilation failed.' }
Push-Location -LiteralPath $scratch
try {
    & $importer
    if ($LASTEXITCODE -ne 0) { throw 'System UIA declarations unavailable.' }
    $inputs = @('src/nearby/HostIdentity.cs', 'src/host/HostWindows.cs', 'src/nearby/SurfaceReader.cs',
        'src/nearby/IndicatorGeometry.cs', 'src/nearby/IndicatorWindows.cs', 'src/nearby/IndicatorArt.cs',
        'src/nearby/NearbyIndicator.cs', 'tests/surface/SurfaceChecks.cs') |
        ForEach-Object { Join-Path $project $_ }
    $exe = Join-Path $scratch 'SurfaceChecks.exe'
    $refs = @('mscorlib','System','System.Core','System.Xml','System.Drawing','System.Windows.Forms') |
        ForEach-Object { '/r:' + (Join-Path $framework ($_ + '.dll')) }
    & $csc /nologo /noconfig /nostdlib+ /langversion:5 /platform:x64 /target:exe /codepage:65001 /optimize+ /warnaserror+ /utf8output ("/link:" + (Join-Path $scratch 'WindowsUia.dll')) ("/out:" + $exe) @refs @inputs
    if ($LASTEXITCODE -ne 0) { throw 'Synthetic surface/identity checks did not compile.' }
    & $exe
    if ($LASTEXITCODE -ne 0) { throw 'Synthetic surface/identity regressions.' }
    $fixture = Join-Path $scratch 'lookalike/OpenAI.Codex_319.45.600.7_x64__2p2nqsd0c76g0/app'
    $lookalike = Join-Path $fixture 'ChatGPT.exe'
    Assert-MonitorTestPath -Path $lookalike
    [void][IO.Directory]::CreateDirectory($fixture)
    Copy-Item -LiteralPath $exe -Destination $lookalike -Force
    & $lookalike --own-process-identity
    if ($LASTEXITCODE -ne 0) { throw 'Real lookalike process identity regression.' }
    $aliasCase = Join-Path $scratch ('aliases-' + [guid]::NewGuid().ToString('N'))
    Assert-MonitorTestPath -Path $aliasCase
    $target = Join-Path $aliasCase 'source'
    [void][IO.Directory]::CreateDirectory($target)
    foreach ($name in @('Fixture.exe', 'Other.exe')) { [IO.File]::WriteAllBytes((Join-Path $target $name), [byte[]]@(17,29)) }
    & $exe --read-fixture-alias $target ($target.ToUpperInvariant())
    if ($LASTEXITCODE -ne 0) { throw 'Physical object identity regression in private fixture.' }
}
finally { Pop-Location }
