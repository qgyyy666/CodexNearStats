# Read CLI metadata directly. No assembly load, product method invocation or UI operation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Baseline,
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$Out
)
$ErrorActionPreference = 'Stop'
function Get-ReleaseMetadata([string]$File) {
    $path = (Get-Item -LiteralPath $File).FullName
    $stream = [IO.File]::OpenRead($path)
    $reader = $null
    try {
        $reader = [Reflection.PortableExecutable.PEReader]::new($stream)
        $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
        $types = @(foreach ($handle in $metadata.TypeReferences) {
            $type = $metadata.GetTypeReference($handle)
            $metadata.GetString($type.Namespace) + '.' + $metadata.GetString($type.Name)
        })
        $members = @(foreach ($handle in $metadata.MemberReferences) {
            $member = $metadata.GetMemberReference($handle)
            if ($member.Parent.Kind -eq [Reflection.Metadata.HandleKind]::TypeReference) {
                $type = $metadata.GetTypeReference([Reflection.Metadata.TypeReferenceHandle]$member.Parent)
                $metadata.GetString($type.Namespace) + '.' + $metadata.GetString($type.Name) + '::' + $metadata.GetString($member.Name)
            }
        })
        $imports = @(foreach ($handle in $metadata.MethodDefinitions) {
            $method = $metadata.GetMethodDefinition($handle)
            if ($method.Attributes -band [Reflection.MethodAttributes]::PinvokeImpl) {
                $import = $method.GetImport()
                $module = $metadata.GetModuleReference($import.Module)
                $metadata.GetString($module.Name) + '::' + $metadata.GetString($import.Name)
            }
        })
        $uniqueImports = @($imports | Sort-Object -Unique)
        $assemblies = @($metadata.AssemblyReferences | ForEach-Object {$metadata.GetString($metadata.GetAssemblyReference($_).Name)} | Sort-Object -Unique)
        [ordered]@{
            sha256 = (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant()
            version = [Diagnostics.FileVersionInfo]::GetVersionInfo($path).FileVersion
            machine = $reader.PEHeaders.CoffHeader.Machine.ToString()
            totalTypeRefs = $metadata.TypeReferences.Count
            totalMemberRefs = $metadata.MemberReferences.Count
            nativeImportCount = $uniqueImports.Count
            nativeImports = $uniqueImports
            assemblyRefs = $assemblies
            networkTypes = @($types | Where-Object {$_ -match '^System\.Net(\.|$)|^Windows\.Networking(\.|$)'} | Sort-Object -Unique)
            networkNative = @($uniqueImports | Where-Object {$_ -match '^(wininet|winhttp|ws2_32|winsock|urlmon|dnsapi|httpapi)(\.dll)?::'})
            crossProcessAndInputNative = @($uniqueImports | Where-Object {$_ -match '::(WriteProcessMemory|ReadProcessMemory|CreateRemoteThread(Ex)?|VirtualAllocEx|SetWindowsHookEx[AW]?|SetWinEventHook|SendInput|keybd_event|mouse_event|SetForegroundWindow|SetFocus|AttachThreadInput|SetCursorPos|SetParent|RegisterHotKey|GetAsyncKeyState|PostMessage[AW]?|SendMessage[AW]?|BitBlt|PrintWindow|SwitchDesktop)$'})
            directControlMembers = @($members | Where-Object {$_ -match '^System\.Diagnostics\.Process::(Start|Kill|CloseMainWindow)|::(CopyFromScreen|SendWait)$|^System\.Windows\.Forms\.Clipboard::'} | Sort-Object -Unique)
            directFileWrites = @($members | Where-Object {$_ -match '^System\.IO\.(File|Directory)::(WriteAll|Append|Create|Delete|Move|Replace|Copy|Set)' } | Sort-Object -Unique)
        }
    } finally {
        if ($reader) { $reader.Dispose() }
        $stream.Dispose()
    }
}
$before = Get-ReleaseMetadata $Baseline
$after = Get-ReleaseMetadata $Candidate
$report = [ordered]@{
    baseline = $before
    candidate = $after
    addedNativeImports = @($after.nativeImports | Where-Object {$_ -notin $before.nativeImports})
    removedNativeImports = @($before.nativeImports | Where-Object {$_ -notin $after.nativeImports})
    addedAssemblyRefs = @($after.assemblyRefs | Where-Object {$_ -notin $before.assemblyRefs})
}
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $Out -Encoding utf8NoBOM
[pscustomobject]@{
    BaselineVersion = $before.version
    CandidateVersion = $after.version
    AddedNativeImports = $report.addedNativeImports -join ', '
    RemovedNativeImports = $report.removedNativeImports -join ', '
    NewAssemblyRefs = $report.addedAssemblyRefs -join ', '
    Json = (Get-Item -LiteralPath $Out).FullName
}
