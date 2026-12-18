<#
  Self-heal: reinstall BackMaster if it is missing, so a PC where a student uninstalled it
  gets it back on its own. Meant to run as SYSTEM, both:
    * at computer startup, and
    * every few minutes, through a scheduled task,
  and to be DEPLOYED FROM GROUP POLICY (or Intune), not installed locally - a task a
  student-administrator can see on their own PC they can also delete, but one pushed by the
  domain is out of their reach and is recreated at the next policy refresh. That is what
  makes the reinstall automatic and makes it survive the student, instead of you doing it by
  hand each time. See scripts\Register-HealTask.ps1 for the scheduled task, and
  docs\check-in-and-reinstall.md for deploying it from Group Policy.

  Usage (run elevated / as SYSTEM):
    .\Install-BackMaster.ps1 -MsiPath \\server\share\BackMaster.msi
    .\Install-BackMaster.ps1 -MsiPath \\server\share\BackMaster.msi -MinVersion 0.4.0

  What it does, in order:
    * If the BackMaster service is present AND (no -MinVersion, or the installed version is
      at least -MinVersion), do nothing. This is the normal case every few minutes, so it is
      cheap and silent.
    * Otherwise run "msiexec /i <MsiPath> /qn /norestart" to install or upgrade.
  Everything is logged to %ProgramData%\BackMaster\heal.log. The script never uninstalls and
  never touches policy.json; it only puts BackMaster back when it is gone.
#>
param(
    [Parameter(Mandatory = $true)][string]$MsiPath,
    [version]$MinVersion,
    [switch]$WhatIfOnly
)

$ErrorActionPreference = "Stop"
$ServiceName = "BackMaster"
$UpgradeCode = "{485687A7-624F-4B4C-A25D-328CCE31939B}"
$LogDir = Join-Path $env:ProgramData "BackMaster"
$Log = Join-Path $LogDir "heal.log"

function Write-Log([string]$text) {
    $line = "{0:u}  {1}" -f (Get-Date), $text
    Write-Host $line
    try {
        if (-not (Test-Path $LogDir)) { New-Item -ItemType Directory -Path $LogDir -Force | Out-Null }
        Add-Content -Path $Log -Value $line
        # Keep the log from growing without bound.
        if ((Get-Item $Log).Length -gt 1MB) {
            Set-Content -Path $Log -Value ((Get-Content $Log -Tail 500))
        }
    } catch { }
}

# The installed version, read from the MSI product registered under our UpgradeCode, or
# $null when BackMaster is not installed at all.
function Get-InstalledVersion {
    if (-not (Get-Service $ServiceName -ErrorAction SilentlyContinue)) { return $null }
    try {
        $installer = New-Object -ComObject WindowsInstaller.Installer
        $products = @($installer.GetType().InvokeMember("RelatedProducts", "GetProperty", $null, $installer, @($UpgradeCode)))
        foreach ($code in $products) {
            $v = $installer.GetType().InvokeMember("ProductInfo", "GetProperty", $null, $installer, @($code, "VersionString"))
            if ($v) { return [version]$v }
        }
    } catch { }
    # Service exists but version is unreadable: treat as installed, unknown version.
    return [version]"0.0.0"
}

$installed = Get-InstalledVersion
$needsInstall =
    ($null -eq $installed) -or
    ($MinVersion -and $installed -lt $MinVersion)

if (-not $needsInstall) {
    # Normal healthy case; stay quiet so the log is not one line every few minutes.
    exit 0
}

if (-not (Test-Path $MsiPath)) {
    Write-Log "BackMaster needs (re)installing (installed: $installed) but the MSI at '$MsiPath' is not reachable."
    exit 2
}

$reason = if ($null -eq $installed) { "not installed" } else { "version $installed < required $MinVersion" }
Write-Log "BackMaster $reason; installing from $MsiPath."

if ($WhatIfOnly) { Write-Log "WhatIfOnly: would run msiexec /i."; exit 0 }

$p = Start-Process msiexec.exe -ArgumentList @("/i", "`"$MsiPath`"", "/qn", "/norestart") -Wait -PassThru
switch ($p.ExitCode) {
    0     { Write-Log "Install succeeded." }
    3010  { Write-Log "Install succeeded (a restart is pending)." }
    1618  { Write-Log "Another install was in progress (1618); will retry next run." }
    default { Write-Log "msiexec exited with $($p.ExitCode)." }
}
exit $p.ExitCode
