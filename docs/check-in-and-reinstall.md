# Noticing removal, and reinstalling automatically

Students on these PCs are local administrators, so nothing running **on** a PC can stop a
determined admin from removing BackMaster, and no second watcher baked into the install
survives them — they remove it the same way they remove everything else. The workable answer
has two halves that live in different places:

1. **Check-in (on the PC):** each PC reports in every minute. One that goes quiet during a
   lesson shows up red on your list, so removal is *noticed*.
2. **Self-heal (above the PC):** a scheduled task, **deployed from Group Policy or Intune**,
   runs as SYSTEM every few minutes and reinstalls BackMaster from a share if it is gone, so
   removal is *undone* a few minutes later without you reinstalling by hand.

The heal task is deployed from the domain on purpose. A task a student sees on their own PC
they can also delete — but a Group Policy / Intune one is recreated at the next policy
refresh, so it is out of their reach. **This needs the PCs to be domain-joined or MDM-managed.
On standalone PCs where students are permanent local admins, there is no robust automatic
reinstall — the real fix there is to stop making students local administrators.**

---

## 1. Check-in

**On the teacher PC**, run the reference server (Python 3, standard library only):

```
python3 server/checkin_server.py          # listens on port 8080
```

Open `http://<teacher-pc>:8080/` during a lesson. Allow the port through the firewall, and
make sure the classroom PCs can reach that address.

**On the classroom PCs**, turn reporting on in the settings (it writes `policy.json`). The
relevant block:

```json
"reporting": {
  "enabled": true,
  "url": "http://192.168.1.10:8080/checkin",
  "intervalSeconds": 60
}
```

Each PC then POSTs its **name and enforcement status only** — never anything about who is
signed in or what they browse. A PC that stops posting for ~2.5 minutes turns red on the
dashboard: that silence means BackMaster was stopped, removed, or the PC is off.

The server only listens. It is a place to *see* quiet PCs; it cannot reach into or control
them. It keeps the list in memory and forgets it when restarted — swap in a real database if
you want history.

## 2. Self-heal (automatic reinstall)

Put `BackMaster.msi` on a share every PC can read, e.g. `\\server\share\BackMaster.msi`.

`scripts\Install-BackMaster.ps1` is the heal step: run as SYSTEM, it checks whether the
BackMaster service is present (and optionally at least `-MinVersion`) and, only if it is
missing, runs `msiexec /i` from the share. It never uninstalls and never touches
`policy.json`. It logs to `%ProgramData%\BackMaster\heal.log`.

`scripts\Register-HealTask.ps1` wraps it in a scheduled task that runs **at startup and every
5 minutes**, so a PC heals within a few minutes of an uninstall instead of waiting for a
reboot:

```
# quick test on ONE PC (elevated):
.\scripts\Register-HealTask.ps1 -MsiPath \\server\share\BackMaster.msi -MinVersion 0.4.0
Start-ScheduledTask -TaskName "BackMaster Heal"
Get-Content $env:ProgramData\BackMaster\heal.log
```

### Deploy it to the classroom from Group Policy

Running the task on each PC by hand does not survive a student who deletes it. Deploy the
same task from the domain instead:

1. **Group Policy Management** → a GPO linked to the classroom PCs' OU.
2. **Computer Configuration → Preferences → Control Panel Settings → Scheduled Tasks** →
   New → *Scheduled Task (At least Windows 7)*.
3. Run as `NT AUTHORITY\SYSTEM`, **Run with highest privileges**, *Run whether user is logged
   on or not*.
4. **Action:** Start a program — `powershell.exe`, arguments:
   `-NoProfile -ExecutionPolicy Bypass -File "C:\ProgramData\BackMaster\heal\Install-BackMaster.ps1" -MsiPath "\\server\share\BackMaster.msi" -MinVersion 0.4.0`
   (copy `Install-BackMaster.ps1` to that path via a GPO file preference, or point the
   argument straight at the script on the share).
5. **Triggers:** At startup; and a second trigger *Repeat task every 5 minutes* indefinitely.

Intune: the same thing as a Win32-app detection-plus-remediation, or a Proactive Remediation
script pair, on the same interval.

Because the GPO owns the task, a student who deletes the local copy gets it back at the next
policy refresh, and a PC that has BackMaster removed reinstalls it on the next 5-minute tick.

---

## Uninstall password (blocks `msiexec /x`)

Since 0.4.0 the MSI refuses to uninstall unless removal has been unlocked with the teacher
phrase. It checks `HKLM\SOFTWARE\BackMaster\Guard\AllowUninstall`. Only the service writes
that value, and it writes 1 only for 15 minutes after the phrase is entered.

**To remove BackMaster (teacher):**

1. Start menu → **BackMaster Settings (Administrator)** → enter the phrase.
2. Last tab (**Достъп**) → **Разреши премахване…** → confirm.
3. Answer **Да** to start the uninstall now. Or answer **Не** and run the `msiexec /x {…}`
   command it shows within 15 minutes.

`scripts\Remove-BackMaster.ps1` does the same from PowerShell: it asks for the phrase first.

**What a student sees:** `msiexec /x` (with or without `BMALLOWUNINSTALL=#1` on the command
line) stops with "BackMaster will not uninstall without the teacher phrase".

**How the service keeps it honest:**

- On every start it writes the value as 0, so the value always exists. A restart closes any
  open window, because the window is kept in the service's memory.
- Every second it resets a 1 it did not write itself, and logs a warning in the Event Log
  (source *BackMaster*).
- Every minute it resets the key's owner to SYSTEM and Administrators to read-only. It takes
  the key back even if an administrator took ownership of it in regedit.

**Upgrades are not blocked:** installing a newer MSI over the old one always works. That is
also the way out if the service is broken.

## The honest limits

- A student admin can block the share, kill `msiexec`, or disable the network while they
  work. Each heal attempt is best-effort and is simply retried on the next tick.
- Someone who boots into Safe Mode, boots from USB, or reimages the disk is beyond anything
  BackMaster or a startup task can do.
- The uninstall password stops the easy paths: `msiexec /x`, the command-line override, the
  public removal script, and casually editing the registry. A determined administrator can
  still get through. For example, a script can take ownership of the Guard key, write 1 and
  start `msiexec` in less than the one second the service needs to notice. Other routes are
  running a process as SYSTEM, editing the cached MSI in `C:\Windows\Installer` with a tool
  like Orca, or booting to Safe Mode. All of these need real Windows knowledge, which is the
  bar you asked for, but none of them is impossible. The Event Log warning and the check-in
  server are how you find out afterwards.
- All of this is an arms race **only because students are local administrators.** Make them
  standard users (no server needed — do it per PC: Settings → Accounts → Other users → Change
  account type → Standard) and the check-in, the local heal task, and the uninstall password
  all become effective, because a standard user cannot run as SYSTEM, delete a scheduled task,
  or uninstall anything. Add a BIOS password and disable USB boot as well.
