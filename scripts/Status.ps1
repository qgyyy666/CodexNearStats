param()
$ErrorActionPreference='Stop'
$account=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
try {$map=[IO.MemoryMappedFiles.MemoryMappedFile]::OpenExisting(('Local\CodexNearStats.Status.'+$account),[IO.MemoryMappedFiles.MemoryMappedFileRights]::Read)}
catch [IO.FileNotFoundException] {[pscustomobject]@{Running=$false}; return}
try {
  $v=$map.CreateViewAccessor(0,0,[IO.MemoryMappedFiles.MemoryMappedFileAccess]::Read)
  try {
    $states=@('','WaitingForCodex','InBackground','LookingForInput','UnsupportedSurface','ConfirmingView','ReadingLog','Ready','Ambiguous','OldSample','Reserved','Unavailable','PartialMetrics','OverlaySuspended','AwaitingUsage')
    for($n=0;$n -lt 5;$n++){
      $before=$v.ReadInt32(0)
      if(($before -band 1) -eq 1){Start-Sleep -Milliseconds 10;continue}
      $state=$v.ReadInt32(16);$when=$v.ReadInt64(8)
      $label=if($state -ge 0 -and $state -lt $states.Count){$states[$state]}else{'Unknown'}
      $result=[pscustomobject]@{
        Running=$true;State=$label;IconVisible=($v.ReadInt32(20) -eq 1);HoverVisible=($v.ReadInt32(24) -eq 1);
        HostProcessId=$v.ReadInt32(28);OriginalRingPercent=$v.ReadInt32(32);ObservedViews=$v.ReadInt32(36);
        ForegroundThreadVerified=($v.ReadInt64(40) -ne 0);BindingChanges=$v.ReadInt32(48);
        HoverOpens=$v.ReadInt32(52);HoverCloses=$v.ReadInt32(56);
        UpdatedUtc=if($when -gt 0){[datetime]::new($when,[DateTimeKind]::Utc)}else{$null}
      }
      if($v.ReadInt32(4) -ge 2 -and $v.Capacity -gt 128){
          $length=$v.ReadInt32(60)
          if($length -gt 0 -and $length -le 1920 -and $length -le $v.Capacity-128){
              $bytes=New-Object byte[] $length
              [void]$v.ReadArray(128,$bytes,0,$length)
              if($v.ReadInt32(0) -ne $before){continue}
              $extra=[Text.Encoding]::UTF8.GetString($bytes)|ConvertFrom-Json
              foreach($name in @('CodexVersion','Checks','AvailableUsageFields','UsageEvidence','RetryAfterSeconds')){
                  $result | Add-Member -NotePropertyName $name -NotePropertyValue $extra.$name
              }
          }
      }
      if($v.ReadInt32(0) -eq $before){$result;return}
    }
    [pscustomobject]@{Running=$true;State='Updating'}
  }finally{$v.Dispose()}
}finally{$map.Dispose()}
