<#
.SYNOPSIS
Manage the current user's Windows activation task for CodexNearStats.exe.
.DESCRIPTION
Status and Validate are read-only. Install subscribes to successful Windows
shell activations of the Codex desktop app. If Codex already runs in this
session, Install also starts the task once. Uninstall removes this task and
stops its scheduled instance. Run from an ordinary interactive user session.
.EXAMPLE
& .\CodexHoverTask.ps1 -Action Validate -HelperExe 'D:\Tools\CodexNearStats.exe'
.EXAMPLE
& .\CodexHoverTask.ps1 -Action Install -HelperExe 'D:\Tools\CodexNearStats.exe'
.EXAMPLE
& .\CodexHoverTask.ps1 -Action Uninstall
#>
[CmdletBinding()]
param(
    [ValidateSet('Status', 'Validate', 'Install', 'Uninstall')]
    [string]$Action = 'Status',
    [string]$HelperExe
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$userSid = $identity.User.Value
$isAdministrator = ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if ($Action -in @('Install', 'Uninstall') -and $isAdministrator) {
    throw 'Run this command from the current user''s ordinary, non-elevated PowerShell.'
}

$taskName = "Codex Near Stats - Codex activation - $userSid"
$source = 'CodexNearStats.WindowsActivation.v1'
$helperName = 'CodexNearStats.exe'
$packageFamily = 'OpenAI.Codex_2p2nqsd0c76g0'
$appId = "$packageFamily!App"
$channel = 'Microsoft-Windows-TWinUI/Operational'
$provider = 'Microsoft-Windows-Immersive-Shell'
$selector = "*[System[Provider[@Name='$provider'] and EventID=1621 and Security[@UserID='$userSid']] and EventData[Data[@Name='ApplicationId']='$appId' and Data[@Name='Result']='0']]"
$subscription = "<QueryList><Query Id='0' Path='$channel'><Select Path='$channel'>$selector</Select></Query></QueryList>"

function Get-OwnedTask($Folder) {
    try {
        $task = $Folder.GetTask($taskName)
    } catch {
        if ($_.Exception.GetBaseException().HResult -eq -2147024894) { return } # ERROR_FILE_NOT_FOUND
        throw
    }
    $definition = $task.Definition
    $principal = $definition.Principal.UserId
    if ($definition.RegistrationInfo.Source -eq $source -and $principal -notin @($userSid, $identity.Name)) {
        try {
            $principal = ([Security.Principal.NTAccount]::new($principal)).Translate([Security.Principal.SecurityIdentifier]).Value
        } catch [Security.Principal.IdentityNotMappedException] { $principal = $null }
    }
    if ($definition.RegistrationInfo.Source -ne $source -or $principal -notin @($userSid, $identity.Name) -or
        $definition.Actions.Count -ne 1 -or $definition.Actions.Item(1).Type -ne 0 -or
        [IO.Path]::GetFileName($definition.Actions.Item(1).Path) -ine $helperName) {
        throw 'The task name is occupied by a different definition. It was left untouched.'
    }
    return $task
}

function Get-TaskStatus($Task) {
    if (-not $Task) { return [pscustomobject]@{ TaskName=$taskName; Registered=$false } }
    return [pscustomobject]@{
        TaskName       = $taskName
        Registered     = $true
        Enabled        = $Task.Enabled
        Instances      = $Task.GetInstances(0).Count
        Executable     = $Task.Definition.Actions.Item(1).Path
        LastRun        = $Task.LastRunTime
        LastTaskResult = $Task.LastTaskResult
    }
}

function Get-CodexDesktopPath {
    $package = Get-AppxPackage -Name 'OpenAI.Codex' | Where-Object PackageFamilyName -eq $packageFamily | Select-Object -First 1
    if (-not $package) { throw 'The expected Codex desktop package is not registered for this user.' }
    $manifest = Get-AppxPackageManifest -Package $package
    $desktop = @($manifest.Package.Applications.Application | Where-Object Id -eq 'App')
    if ($desktop.Count -ne 1 -or [string]::IsNullOrWhiteSpace($desktop[0].Executable)) {
        throw 'Could not resolve the desktop executable for the expected Codex application ID.'
    }
    return [IO.Path]::GetFullPath((Join-Path $package.InstallLocation $desktop[0].Executable))
}

function Test-DesktopRunning([string]$DesktopPath) {
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $processName = [IO.Path]::GetFileNameWithoutExtension($DesktopPath)
    $matching = Get-Process -Name $processName -ErrorAction SilentlyContinue | Where-Object {
        $_.SessionId -eq $session -and $_.Path -eq $DesktopPath
    } | Select-Object -First 1
    return [bool]$matching
}

$scheduler = New-Object -ComObject 'Schedule.Service'
$scheduler.Connect()
$folder = $scheduler.GetFolder('\')
$existing = Get-OwnedTask $folder

if ($Action -eq 'Status') { Get-TaskStatus $existing; return }

if ($Action -eq 'Uninstall') {
    if ($existing) {
        $existing.Enabled = $false
        if ($existing.GetInstances(0).Count -gt 0) {
            try { $existing.Stop(0) } catch {
                if ($_.Exception.GetBaseException().HResult -ne -2147216629) { throw } # SCHED_E_TASK_NOT_RUNNING
            }
            $deadline = [DateTime]::UtcNow.AddSeconds(5)
            while ($existing.GetInstances(0).Count -gt 0) {
                if ([DateTime]::UtcNow -ge $deadline) {
                    throw 'The task is disabled. Its running instance has not exited yet. Retry Uninstall after it exits.'
                }
                Start-Sleep -Milliseconds 100
            }
        }
        $folder.DeleteTask($taskName, 0)
    }
    Get-TaskStatus (Get-OwnedTask $folder)
    return
}

if ([string]::IsNullOrWhiteSpace($HelperExe)) { $HelperExe = Join-Path $PSScriptRoot $helperName }
$helperPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($HelperExe)
if ([IO.Path]::GetFileName($helperPath) -ine $helperName) { throw "Expected $helperName." }
$helperExists = [IO.File]::Exists($helperPath)
if ($Action -eq 'Install' -and -not $helperExists) { throw "Helper executable not found at $helperPath." }
$desktopPath = Get-CodexDesktopPath
$eventLog = Get-WinEvent -ListLog $channel
if (-not $eventLog.IsEnabled) { throw "The required event channel is disabled: $channel." }

$definition = $scheduler.NewTask(0)
$definition.RegistrationInfo.Source = $source
$definition.RegistrationInfo.Author = $identity.Name
$definition.RegistrationInfo.Description = 'Starts the local hover helper when Windows activates Codex for this user.'
$definition.Principal.Id = 'CurrentUser'
$definition.Principal.UserId = $userSid
$definition.Principal.LogonType = 3 # TASK_LOGON_INTERACTIVE_TOKEN
$definition.Principal.RunLevel = 0 # TASK_RUNLEVEL_LUA
$settings = $definition.Settings
$settings.Enabled = $true
$settings.Hidden = $false
$settings.MultipleInstances = 2 # TASK_INSTANCES_IGNORE_NEW
$settings.ExecutionTimeLimit = 'PT0S'
$settings.DisallowStartIfOnBatteries = $false
$settings.StopIfGoingOnBatteries = $false
$settings.RunOnlyIfIdle = $false
$settings.WakeToRun = $false
$settings.StartWhenAvailable = $false
$settings.AllowDemandStart = $true
$trigger = $definition.Triggers.Create(0) # TASK_TRIGGER_EVENT
$trigger.Id = 'CodexShellActivation'
$trigger.ExecutionTimeLimit = 'PT0S'
$trigger.Subscription = $subscription
$definition.Actions.Context = 'CurrentUser'
$execAction = $definition.Actions.Create(0) # TASK_ACTION_EXEC
$execAction.Path = $helperPath
$execAction.WorkingDirectory = [IO.Path]::GetDirectoryName($helperPath)

if ($Action -eq 'Validate') {
    # TASK_VALIDATE_ONLY validates with the Windows scheduler without registering.
    [void]$folder.RegisterTaskDefinition($taskName, $definition, 1, $userSid, $null, 3, $null)
    try {
        $recent = Get-WinEvent -FilterXml ([xml]$subscription) -MaxEvents 1
    } catch {
        if ($_.FullyQualifiedErrorId -notlike 'NoMatchingEventsFound*') { throw }
        $recent = $null
    }
    return [pscustomobject]@{
        TaskXmlValid             = $true
        Trigger                  = 'TWinUI 1621, current user, Codex AppId, Result=0'
        LatestMatchingActivation = if ($recent) { $recent.TimeCreated } else { $null }
        HelperPresent            = $helperExists
        DesktopActiveThisSession = Test-DesktopRunning $desktopPath
        ElevatedToken            = $isAdministrator
        AlreadyRegistered        = [bool]$existing
    }
}

# Use CREATE or UPDATE separately so a concurrent name collision cannot be
# silently replaced by a create-or-update request after a missing-task check.
$registrationFlag = if ($existing) { 4 } else { 2 }
$installed = $folder.RegisterTaskDefinition($taskName, $definition, $registrationFlag, $userSid, $null, 3, $null)
$bootstrap = 'Codex not running in this session'
if (Test-DesktopRunning $desktopPath) {
    if ($installed.GetInstances(0).Count -gt 0) {
        $bootstrap = 'Already running as a scheduled instance'
    } else {
        [void]$installed.Run($null)
        $bootstrap = 'Requested for the current Codex session'
    }
}
$status = Get-TaskStatus (Get-OwnedTask $folder)
$status | Add-Member -NotePropertyName Bootstrap -NotePropertyValue $bootstrap -PassThru
