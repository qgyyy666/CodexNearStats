param([string]$ScratchDir)
$ErrorActionPreference='Stop'
$project=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $project 'scripts/SafePaths.ps1')
if(-not $ScratchDir){$ScratchDir=Join-Path ([IO.Path]::GetTempPath()) ('NearAccess-'+[guid]::NewGuid().ToString('N'))}
$scratch=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchDir)
Assert-MonitorTestPath -Path $scratch
[void][IO.Directory]::CreateDirectory($scratch)
$fx=Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$csc=Join-Path $fx 'csc.exe'
$import=Join-Path $scratch 'ImportSystemUia.exe'
& $csc /nologo /langversion:5 /platform:x64 ('/out:'+$import) (Join-Path $project 'scripts/ImportSystemUia.cs')
if($LASTEXITCODE){throw 'Could not compile UIA importer.'}
Push-Location -LiteralPath $scratch
try{
    & $import
    if($LASTEXITCODE){throw 'Could not import the system UIA types.'}
    $sources=@(Get-ChildItem -LiteralPath (Join-Path $project 'src') -Recurse -Filter '*.cs' -File | Sort-Object FullName | ForEach-Object FullName)
    $refs=@('mscorlib','System','System.Core','System.Drawing','System.Web.Extensions','System.Windows.Forms','System.Security','System.Xml','System.Numerics') | ForEach-Object {'/r:'+(Join-Path $fx ($_+'.dll'))}
    $exe=Join-Path $scratch 'AccessChecks.exe'
    & $csc /nologo /noconfig /nostdlib+ /langversion:5 /platform:x64 /target:exe /optimize+ /warnaserror+ /codepage:65001 /utf8output /main:ReasoningAccessChecks ('/link:'+(Join-Path $scratch 'WindowsUia.dll')) ('/out:'+$exe) @refs @sources (Join-Path $PSScriptRoot 'AccessChecks.cs')
    if($LASTEXITCODE){throw 'Could not compile the reasoning access checks.'}
    & $exe
    if($LASTEXITCODE){throw 'Reasoning archive or view access regression.'}
}finally{Pop-Location}
