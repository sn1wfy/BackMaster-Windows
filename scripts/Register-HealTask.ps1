<#
  Registers the scheduled task that makes BackMaster reinstall itself a few minutes after a
  student removes it. The task runs Install-BackMaster.ps1 as SYSTEM, at startup and then
  every -EveryMinutes minutes forever, whether or not anyone is logged on.

  For ONE PC, as a quick test, run this elevated on that PC. For a CLASSROOM, do not run it
  on each PC by hand - deploy the same task from Group Policy (Computer Configuration >
  Preferences > Control Panel Settings > Scheduled Tasks) or Intune, so a student who deletes
  the local task gets it recreated at the next policy refresh. See
  docs\check-in-and-reinstall.md. This script is the single-PC form of that task.

  Usage (elevated):
    .\Register-HealTask.ps1 -MsiPath \\server\share\BackMaster.msi
    .\Register-HealTask.ps1 -MsiPath \\server\share\BackMaster.msi -MinVersion 0.4.0 -EveryMinutes 5
    .\Register-HealTask.ps1 -Remove
#>
param(
    [string]$MsiPath,
    [version]$MinVersion,
    [int]$EveryMinutes = 5,
    [string]$ScriptPath = (Join-Path $PSScriptRoot "Install-BackMaster.ps1"),
    [switch]$Remove
)

$ErrorActionPreference = "Stop"
$TaskName = "BackMaster Heal"

if ($Remove) {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
    Write-Host "Removed scheduled task '$TaskName'." -ForegroundColor Green
    exit 0
}

if (-not $MsiPath) { throw "Provide -MsiPath (e.g. \\server\share\BackMaster.msi)." }

# Put the heal script somewhere SYSTEM can always reach, independent of where this repo sits.
$installDir = Join-Path $env:ProgramData "BackMaster\heal"
if (-not (Test-Path $installDir)) { New-Item -ItemType Directory -Path $installDir -Force | Out-Null }
$localScript = Join-Path $installDir "Install-BackMaster.ps1"
Copy-Item $ScriptPath $localScript -Force

$argLine = "-NoProfile -ExecutionPolicy Bypass -File `"$localScript`" -MsiPath `"$MsiPath`""
if ($MinVersion) { $argLine += " -MinVersion $MinVersion" }

$action    = New-ScheduledTaskAction -Execute "powershell.exe" -Argument $argLine
$atStartup = New-ScheduledTaskTrigger -AtStartup
$repeating = New-ScheduledTaskTrigger -Once -At (Get-Date) `
                -RepetitionInterval (New-TimeSpan -Minutes $EveryMinutes) `
                -RepetitionDuration ([TimeSpan]::MaxValue)
$principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
                -StartWhenAvailable -MultipleInstances IgnoreNew

Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger @($atStartup, $repeating) `
    -Principal $principal -Settings $settings -Force | Out-Null

Write-Host "Registered '$TaskName': heals at startup and every $EveryMinutes min from $MsiPath." -ForegroundColor Green
Write-Host "Test it now with:  Start-ScheduledTask -TaskName '$TaskName'  then check %ProgramData%\BackMaster\heal.log"
