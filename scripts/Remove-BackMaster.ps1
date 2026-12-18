<#
  Emergency removal: puts the PC back the way it was before BackMaster, even if the MSI
  is missing or the uninstall fails half-way. Run from an elevated PowerShell:

    powershell -ExecutionPolicy Bypass -File .\scripts\Remove-BackMaster.ps1            # remove everything
    powershell -ExecutionPolicy Bypass -File .\scripts\Remove-BackMaster.ps1 -KeepData  # keep policy.json + phrase
    powershell -ExecutionPolicy Bypass -File .\scripts\Remove-BackMaster.ps1 -DryRun    # only report (no admin needed)
    powershell -ExecutionPolicy Bypass -File .\scripts\Remove-BackMaster.ps1 -ResetPhrase  # only forget the unlock phrase

  -ResetPhrase leaves BackMaster installed and running and only deletes the phrase and the
  record that one was set, so "BackMaster Settings (Administrator)" offers first-time setup
  again. Use it when the phrase is forgotten, or when the settings report that the phrase
  file was removed or damaged.

  BackMaster's data folder, install folder, registry key and service controls are
  writable only by SYSTEM (students are local administrators, so Administrators get read
  access only). The steps that remove them therefore run as SYSTEM through a one-off
  scheduled task, which also works on any Windows display language. BackMaster does not
  appear in Settings > Apps. This script, or BackMaster Settings > "Разреши премахване", uninstalls
  it; both ask for the teacher phrase, and a bare "msiexec /x" is refused without it.

  Every step is safe to repeat. The hosts file is backed up before it is changed.
#>
param(
    [switch]$KeepData,
    [switch]$ResetPhrase,
    [string]$Phrase,
    [switch]$DryRun
)

$ErrorActionPreference = "Continue"
$UpgradeCode = "{485687A7-624F-4B4C-A25D-328CCE31939B}"
$Hosts = Join-Path $env:SystemRoot "System32\drivers\etc\hosts"
$DataDir = Join-Path $env:ProgramData "BackMaster"
$BeginMarker = "# BEGIN BackMaster (managed automatically - do not edit)"
$EndMarker = "# END BackMaster"
$GuardKey = "HKLM\SOFTWARE\BackMaster\Guard"

function Step([string]$text) { Write-Host "==> $text" -ForegroundColor Cyan }
function Act([string]$text, [scriptblock]$action) {
    if ($DryRun) { Write-Host "    would: $text" -ForegroundColor Yellow }
    else { Write-Host "    $text"; & $action }
}

# Runs "cmd.exe /c <command>" as LocalSystem through a one-off scheduled task and waits for
# it. Only SYSTEM can change BackMaster's protected files and registry key without first
# taking ownership of each one.
function Invoke-AsSystem([string]$what, [string]$command) {
    $name = "BackMaster-Cleanup-" + [guid]::NewGuid().ToString("N")
    $action = New-ScheduledTaskAction -Execute (Join-Path $env:SystemRoot "System32\cmd.exe") -Argument "/c $command"
    $principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
    Register-ScheduledTask -TaskName $name -Action $action -Principal $principal -Force | Out-Null
    try {
        Start-ScheduledTask -TaskName $name
        $notYetRun = 267011   # SCHED_S_TASK_HAS_NOT_RUN
        $deadline = (Get-Date).AddSeconds(60)
        do {
            Start-Sleep -Milliseconds 500
            $state = (Get-ScheduledTask -TaskName $name).State
            $result = (Get-ScheduledTaskInfo -TaskName $name).LastTaskResult
        } while (($state -eq "Running" -or $result -eq $notYetRun) -and (Get-Date) -lt $deadline)
        if ($result -ne 0) { Write-Host "    $what ended with code $result" -ForegroundColor Yellow }
    }
    finally {
        Unregister-ScheduledTask -TaskName $name -Confirm:$false
    }
}

$elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $elevated -and -not $DryRun) {
    Write-Host "Run this from an elevated PowerShell (right-click > Run as administrator)." -ForegroundColor Red
    exit 1
}

# One request/reply over the service's named pipe (newline-delimited JSON; the server closes
# after each). Returns the parsed reply, or $null if the service is not reachable.
function Send-ServiceRequest([hashtable]$request) {
    try {
        $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'BackMaster.Service', [System.IO.Pipes.PipeDirection]::InOut)
        $pipe.Connect(5000)
        $writer = New-Object System.IO.StreamWriter($pipe); $writer.AutoFlush = $true
        $reader = New-Object System.IO.StreamReader($pipe)
        $writer.WriteLine(($request | ConvertTo-Json -Compress))
        $line = $reader.ReadLine()
        $pipe.Dispose()
        if ($line) { return ($line | ConvertFrom-Json) }
    } catch { }
    return $null
}

# The destructive steps below remove BackMaster completely, so - like the installer's own
# uninstall - they are gated on the teacher phrase. This asks the running service to verify it
# and open the uninstall window; a student who downloads this script cannot get past here
# without the phrase. (-DryRun and -ResetPhrase do not reach this.)
function Request-Authorization {
    if ($DryRun) { return $true }
    $probe = Send-ServiceRequest @{ command = "status" }
    if ($null -eq $probe) {
        Write-Host "The BackMaster service is not reachable, so removal cannot be authorised here." -ForegroundColor Yellow
        Write-Host "Start the BackMaster service and rerun, or use -ResetPhrase if the phrase is lost." -ForegroundColor Yellow
        return $false
    }
    $secret = if ($Phrase) { $Phrase } else { Read-Host "Enter the BackMaster teacher phrase to confirm removal" }
    $unlock = Send-ServiceRequest @{ command = "unlock"; phrase = $secret }
    if ($null -eq $unlock -or -not $unlock.ok -or -not $unlock.token) {
        Write-Host "Phrase not accepted ($($unlock.unlock)); nothing was removed." -ForegroundColor Red
        return $false
    }
    $allow = Send-ServiceRequest @{ command = "allow-uninstall"; token = $unlock.token }
    if ($null -eq $allow -or -not $allow.ok) {
        Write-Host "Could not authorise the uninstall; nothing was removed." -ForegroundColor Red
        return $false
    }
    Write-Host "Phrase accepted; removal authorised." -ForegroundColor Green
    return $true
}

if ($ResetPhrase) {
    Step "Unlock phrase"
    $verifier = Join-Path $DataDir "private\unlock.verifier"
    Act "delete the phrase verifier and the record that a phrase was set" {
        Invoke-AsSystem "Phrase reset" "del /f /q `"$verifier`" 2>nul & reg.exe delete `"$GuardKey`" /f >nul 2>&1 & exit /b 0"
    }
    Write-Host ""
    Write-Host $(if ($DryRun) { "Dry run finished; nothing was changed." } else { "Done. Open `"BackMaster Settings (Administrator)`" from the Start menu to set a new phrase." }) -ForegroundColor Green
    exit 0
}

if (-not (Request-Authorization)) { exit 1 }

Step "Tray"
Get-Process BackMaster.Tray -ErrorAction SilentlyContinue | ForEach-Object {
    Act "stop tray process $($_.Id)" { Stop-Process -Id $_.Id -Force }
}

Step "Windows Installer package"
$installer = New-Object -ComObject WindowsInstaller.Installer
$products = @($installer.GetType().InvokeMember("RelatedProducts", "GetProperty", $null, $installer, @($UpgradeCode)))
if ($products.Count -eq 0) { Write-Host "    not installed" }
foreach ($code in $products) {
    Act "msiexec /x $code" {
        $p = Start-Process msiexec.exe -ArgumentList "/x", $code, "/qb", "/norestart" -Wait -PassThru
        Write-Host "    msiexec exit code $($p.ExitCode) (0 or 3010 = OK)"
    }
}

Step "Service (in case the uninstall did not remove it)"
$svc = Get-Service BackMaster -ErrorAction SilentlyContinue
if ($svc) {
    # Only SYSTEM may stop or delete the service (it locks its own controls against
    # administrators), so this runs as SYSTEM too.
    Act "stop and delete the BackMaster service (as SYSTEM)" {
        Invoke-AsSystem "Service removal" "sc.exe stop BackMaster >nul 2>&1 & sc.exe delete BackMaster"
    }
} else { Write-Host "    not present" }
Get-Process BackMaster.Service -ErrorAction SilentlyContinue | ForEach-Object {
    Act "kill leftover service process $($_.Id)" { Stop-Process -Id $_.Id -Force }
}

Step "Hosts file"
$text = [IO.File]::ReadAllText($Hosts, [Text.Encoding]::GetEncoding(28591))
if ($text.Contains($BeginMarker)) {
    $lines = $text -split "`r?`n"
    $inside = $false
    $kept = foreach ($line in $lines) {
        if (-not $inside -and $line.Trim() -eq $BeginMarker) { $inside = $true; continue }
        if ($inside) { if ($line.Trim() -eq $EndMarker) { $inside = $false }; continue }
        $line
    }
    $removed = ($lines.Count - @($kept).Count)
    Act "remove BackMaster section ($removed lines), backup at hosts.backmaster-backup" {
        Copy-Item $Hosts "$Hosts.backmaster-backup" -Force
        Set-ItemProperty $Hosts -Name IsReadOnly -Value $false
        [IO.File]::WriteAllText($Hosts, ($kept -join "`r`n"), [Text.Encoding]::GetEncoding(28591))
        ipconfig /flushdns | Out-Null
    }
} else { Write-Host "    no BackMaster section" }

Step "Registry (autostart + browser DNS policies set by the installer)"
$values = @(
    @("HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "BackMasterTray"),
    @("HKLM:\SOFTWARE\Policies\Google\Chrome", "DnsOverHttpsMode"),
    @("HKLM:\SOFTWARE\Policies\Microsoft\Edge", "DnsOverHttpsMode"),
    @("HKLM:\SOFTWARE\Policies\Google\Chrome", "BuiltInDnsClientEnabled"),
    @("HKLM:\SOFTWARE\Policies\Microsoft\Edge", "BuiltInDnsClientEnabled"),
    @("HKLM:\SOFTWARE\Policies\BraveSoftware\Brave", "DnsOverHttpsMode"),
    @("HKLM:\SOFTWARE\Policies\Mozilla\Firefox\DNSOverHTTPS", "Enabled"),
    @("HKLM:\SOFTWARE\Policies\Mozilla\Firefox\DNSOverHTTPS", "Locked")
)
foreach ($v in $values) {
    if (Get-ItemProperty -Path $v[0] -Name $v[1] -ErrorAction SilentlyContinue) {
        Act "delete $($v[0])\$($v[1])" { Remove-ItemProperty -Path $v[0] -Name $v[1] -Force }
    }
}
if (Test-Path "HKLM:\SOFTWARE\BackMaster\Guard") {
    # Writable only by SYSTEM, so Remove-Item below could not delete it.
    Act "delete $GuardKey (as SYSTEM)" { Invoke-AsSystem "Registry cleanup" "reg.exe delete `"$GuardKey`" /f" }
}
if (Test-Path "HKLM:\SOFTWARE\BackMaster") { Act "delete HKLM\SOFTWARE\BackMaster" { Remove-Item "HKLM:\SOFTWARE\BackMaster" -Recurse -Force } }

Step "DNS lookup log (turned on by BackMaster for the fox)"
if (Test-Path (Join-Path $DataDir "dnslog-enabled-by-backmaster")) {
    Act "turn the Microsoft-Windows-DNS-Client/Operational log off again" {
        wevtutil.exe sl Microsoft-Windows-DNS-Client/Operational /e:false
    }
} else { Write-Host "    not changed by BackMaster" }

Step "Data folder $DataDir"
if (-not (Test-Path $DataDir)) { Write-Host "    not present" }
elseif ($KeepData) { Write-Host "    kept (-KeepData)" }
else {
    Act "delete $DataDir (as SYSTEM)" { Invoke-AsSystem "Data folder removal" "rd /s /q `"$DataDir`"" }
}

Step "Program files"
# The service locks this folder like a system file: SYSTEM owns it and everything in it,
# and Administrators may only read. The service was stopped above, so it will not reassert
# the lock; SYSTEM still has full control and removes it.
$programDir = Join-Path $env:ProgramFiles "BackMaster"
if (Test-Path $programDir) {
    Act "delete $programDir (as SYSTEM)" { Invoke-AsSystem "Program folder removal" "rd /s /q `"$programDir`"" }
} else { Write-Host "    not present" }

Write-Host ""
Write-Host $(if ($DryRun) { "Dry run finished; nothing was changed." } else { "Done. Restart the browsers (chrome://policy should no longer list DnsOverHttpsMode)." }) -ForegroundColor Green
