<#
  install_ricciarelli_collector.ps1 -- deploy + register the Ricciarelli collectors as
  auto-starting scheduled tasks, modeled on the PC01 collector task
  (Administrateur / S4U / Highest, hidden, WITH -Write), triggered once at boot plus a time
  trigger that repeats every minute.
  RIC2 does one -Once poll per tick. RIC1 runs as -Loop on ONE open connection (its panel
  stops answering after ~1630 connections); its 1-minute trigger only starts it again when
  it has stopped. Registers one task per panel:
    SPIGA - Ricciarelli RIC1 Collector  -> 10.16.36.153  (Line RIC1)
    SPIGA - Ricciarelli RIC2 Collector  -> 10.16.36.154  (Line RIC2, -Source Log: tails
                                           ControlTerm's MessageLog over the panel share)
  Survives reboot. Re-runnable (idempotent). RIC2 needs the panel's Windows account,
  stored once (DPAPI) with -Ric2User/-Ric2Password; it is kept across reinstalls.

  Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File install_ricciarelli_collector.ps1 [-Ric2User u -Ric2Password p]
          powershell ... install_ricciarelli_collector.ps1 -Uninstall
#>
param([switch]$Uninstall, [string]$Ric2User = '', [string]$Ric2Password = '')
$ErrorActionPreference='Stop'
$DeployDir = 'C:\ProgramData\SpigaRicciarelliCollector'
$DeployPs1 = Join-Path $DeployDir 'ricciarelli_collector.ps1'
$SrcPs1    = Join-Path $PSScriptRoot 'ricciarelli_collector.ps1'
$Panels = @(
  @{ Task='SPIGA - Ricciarelli RIC1 Collector'; Ip='10.16.36.153'; Line='RIC1'; Mode='-Loop -MaxRunHours 24'; Limit=(New-TimeSpan -Days 2); Extra='' },
  @{ Task='SPIGA - Ricciarelli RIC2 Collector'; Ip='10.16.36.154'; Line='RIC2'; Mode='-Once'; Limit=(New-TimeSpan -Minutes 2); Extra=' -Source Log' }
)

if($Uninstall){
  foreach($p in $Panels){ Stop-ScheduledTask -TaskName $p.Task -ErrorAction SilentlyContinue; Unregister-ScheduledTask -TaskName $p.Task -Confirm:$false -ErrorAction SilentlyContinue }
  "Uninstalled: RIC1 + RIC2 collector tasks removed. (Deployed script + logs left in $DeployDir.)"
  return
}

# 1) deploy the script to a stable location
New-Item -ItemType Directory -Force -Path $DeployDir | Out-Null
Copy-Item $SrcPs1 $DeployPs1 -Force
"deployed -> $DeployPs1"
if($Ric2User -and $Ric2Password){
  & $DeployPs1 -Ip 10.16.36.154 -Line RIC2 -Source Log -SetCredential -CredUser $Ric2User -CredPassword $Ric2Password | Out-Null
  "RIC2 panel account stored -> $(Join-Path $DeployDir 'Ricciarelli_RIC2.cred')"
} elseif(-not (Test-Path (Join-Path $DeployDir 'Ricciarelli_RIC2.cred'))){
  "WARNING: no RIC2 panel account stored; rerun with -Ric2User/-Ric2Password or RIC2 cannot read .154's log."
}

# 2) register one scheduled task per panel (mirror of SPIGA - PC01 Collector)
foreach($p in $Panels){
  # RIC1 runs all day: unregistering alone would leave the old script running.
  Stop-ScheduledTask -TaskName $p.Task -ErrorAction SilentlyContinue
  Unregister-ScheduledTask -TaskName $p.Task -Confirm:$false -ErrorAction SilentlyContinue
  $action = New-ScheduledTaskAction -Execute 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' `
    -Argument ("-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$DeployPs1`" {3} -Write -Ip {0} -Line {1}{2}" -f $p.Ip,$p.Line,$p.Extra,$p.Mode)
  $tBoot = New-ScheduledTaskTrigger -AtStartup
  $tNow  = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1)
  $rep = (New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes 1) -RepetitionDuration ([TimeSpan]::FromDays(3650))).Repetition
  # Only the time trigger repeats; it keeps its every-minute schedule across reboots.
  # The boot trigger runs once. If it repeated too, a -Once run (RIC2, ~2 s) would
  # happen twice a minute after every reboot, one tick per trigger.
  $tNow.Repetition = $rep
  $principal = New-ScheduledTaskPrincipal -UserId 'Administrateur' -LogonType S4U -RunLevel Highest
  $settings  = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit $p.Limit `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
  Register-ScheduledTask -TaskName $p.Task -Action $action -Trigger @($tBoot,$tNow) -Principal $principal -Settings $settings `
    -Description ("Reads Ricciarelli CPM checkweigher {0} and writes produzione/lotto rows for line {1}. See tools/pc01-bridge/ricciarelli_collector.ps1." -f $p.Ip,$p.Line) | Out-Null
  Start-ScheduledTask -TaskName $p.Task
  "registered + started: $($p.Task)  ($($p.Ip) -> $($p.Line))"
}
"done. logs: C:\StatsLog\Ricciarelli_RIC1_collector.log / Ricciarelli_RIC2_collector.log"
