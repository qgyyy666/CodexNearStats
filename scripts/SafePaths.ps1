# Shared by the optional build and verification scripts. Does not create or change the supplied path.
function Assert-MonitorTestPath {
    param([Parameter(Mandatory=$true)][string]$Path)
    $full = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    if ($full -notmatch '^[A-Za-z]:[\\/]' -or $full.Substring(2).Contains(':')) {
        throw 'Choose a regular local-disk path.'
    }
    $full = [IO.Path]::GetFullPath($full)
    $disk = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($full))
    if ($disk.DriveType -notin @([IO.DriveType]::Fixed,[IO.DriveType]::Removable,[IO.DriveType]::Ram)) {
        throw 'A local volume is required.'
    }
    $blocked = @( (Join-Path $env:USERPROFILE '.codex'), $env:CODEX_HOME,
        (Join-Path $env:APPDATA 'Codex'), (Join-Path $env:APPDATA 'OpenAI\Codex'),
        (Join-Path $env:LOCALAPPDATA 'Codex'), (Join-Path $env:LOCALAPPDATA 'OpenAI\Codex'),
        (Join-Path $env:LOCALAPPDATA 'Programs\OpenAI\Codex'), (Join-Path $env:LOCALAPPDATA 'Packages\OpenAI.Codex_2p2nqsd0c76g0') )
    foreach ($name in $blocked) {
        if ([string]::IsNullOrWhiteSpace($name)) { continue }
        $protectedRoot = [IO.Path]::GetFullPath($name).TrimEnd('\')
        if ($full.Equals($protectedRoot, [StringComparison]::OrdinalIgnoreCase) -or $full.StartsWith($protectedRoot+'\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'The monitor cannot write into a Codex application, configuration or data directory.'
        }
    }
    $part = $full
    while ($part) {
        $name = [IO.Path]::GetFileName($part)
        if ($name -in @('.codex','WindowsApps')) { throw 'Choose a directory separate from Codex.' }
        $item = Get-Item -Force -LiteralPath $part -ErrorAction SilentlyContinue
        if ($item -and (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.LinkType -eq 'HardLink')) {
            throw 'Linked build and verification destinations are not supported.'
        }
        $part = [IO.Path]::GetDirectoryName($part)
    }
}
