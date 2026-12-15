# Installing SnelsonServer MailBridge

How to install, upgrade, repair, roll back and remove *SnelsonServer MailBridge – Microsoft 365
Email Migration* on Windows.

> **Status.** The installer and the deployment scripts are built and exercised on a Windows build
> machine by the *Windows validation* workflow (install, detection, upgrade, health, uninstall, data
> removal). They have **not yet been used on a real PC or from an RMM running as SYSTEM**.
> `installer/README.md` contains the checklist ("Not yet validated on Windows") to complete on a test
> machine before these instructions are relied upon.

## At a glance

| | |
| --- | --- |
| Package | `SnelsonServer.MailBridge-<version>-x64.msi` (Windows Installer, per machine, 64-bit Windows only) |
| Needs | Administrator rights (or SYSTEM through an RMM). No .NET installation: the runtime is included. Classic Outlook is needed only for Outlook/PST sources and is never installed, changed or closed by setup. |
| Installs to | `C:\Program Files\SnelsonServer\MailBridge\` |
| Starts | For each user at sign-in (`MailBridge.UI.exe --startup`), or from the Start menu. Never as a service, never as SYSTEM. |
| Restart | Never forced. Exit code 3010 means "finished, restart needed to replace files that were in use". |

## Quick start on a clean machine

In an **elevated** PowerShell window, in the folder containing the MSI and the `deploy` scripts:

```powershell
# 1. Check the download against SHA256SUMS.txt from the build
$msi = (Resolve-Path .\SnelsonServer.MailBridge-0.1.0-x64.msi).Path
(Get-FileHash $msi -Algorithm SHA256).Hash

# 2. Install silently (the script verifies the hash again, logs, and returns 0, 3010 or 1)
.\deploy\Install-MailBridge.ps1 -InstallerPath $msi -Sha256 '<the 64-character hash from SHA256SUMS.txt>'

# 3. Confirm
.\deploy\Detect-MailBridge.ps1          # prints 0.1.0, exit code 0
```

Then, as the user whose mail is to be migrated: open **SnelsonServer MailBridge** from the Start
menu and follow the set-up. From the next sign-in onwards it starts by itself in the notification
area. Closing the window minimises it; it keeps working.

If PowerShell refuses to run the scripts, start them with
`powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\deploy\Install-MailBridge.ps1 ...`.

Without the scripts, the plain equivalent is:

```bat
msiexec /i "SnelsonServer.MailBridge-0.1.0-x64.msi" /qn /norestart REBOOT=ReallySuppress /l*v "%TEMP%\MailBridge-install.log"
```

Unsigned test builds show "Unknown publisher" and may be blocked by SmartScreen when run
interactively; see `installer/README.md`, "Code signing".

## Command reference (silent)

All commands need elevation. `/qn` = no user interface; `/norestart REBOOT=ReallySuppress` = never
restart; `/l*v` = verbose log. msiexec returns 0 (success), 3010 (success, restart required) or an
error code (1603 is the generic failure; 1618 means another installation is running).

| Action | With the deployment kit | Plain msiexec |
| --- | --- | --- |
| Install | `.\deploy\Install-MailBridge.ps1 -InstallerPath <msi, UNC or https URL> -Sha256 <hash>` | `msiexec /i "<msi>" /qn /norestart REBOOT=ReallySuppress /l*v "<log>"` |
| Upgrade | `.\deploy\Upgrade-MailBridge.ps1 -InstallerPath <newer msi> -Sha256 <hash>` | `msiexec /i "<newer msi>" /qn /norestart REBOOT=ReallySuppress /l*v "<log>"` |
| Repair | (use msiexec) | `msiexec /fa "<same msi>" /qn /norestart REBOOT=ReallySuppress /l*v "<log>"` or `msiexec /fa {ProductCode} ...` |
| Uninstall | `.\deploy\Uninstall-MailBridge.ps1` | `msiexec /x "<same msi>" /qn /norestart REBOOT=ReallySuppress /l*v "<log>"` or `msiexec /x {ProductCode} ...` |
| Detect | `.\deploy\Detect-MailBridge.ps1 [-MinimumVersion 0.2.0]` | – |
| Health | `.\deploy\Get-MailBridgeHealth.ps1` | – |

To give every user of the computer the Entra application (client) ID at the same time, add
`-EntraClientId <guid>` to the install command ([entra-setup.md](entra-setup.md) §3). It is written
to `HKLM\SOFTWARE\SnelsonServer\MailBridge\EntraClientId`, also when the package turns out to be
installed already, so the same command can be run again later just to set or change the ID. The
MSI itself has no property for it.

The ProductCode changes with every build. To find the installed one:

```powershell
Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' |
    Where-Object { $_.GetValue('DisplayName') -eq 'SnelsonServer MailBridge' } |
    Select-Object PSChildName, @{ n = 'Version'; e = { $_.GetValue('DisplayVersion') } }
```

The UpgradeCode never changes: `{19773C68-79B3-4114-BB1C-D00F22EA6F50}`.

Script exit codes: `0` success; `3010` success, restart required; `1` failure (see the log);
`2` invalid arguments. Code 2 is returned for every mistake in the arguments (a missing or
malformed value, a misspelt parameter name), before anything on the computer is looked at or
changed. `-Sha256` is mandatory for URL sources; a mismatch stops before msiexec runs. Script and
msiexec logs are written to `C:\ProgramData\SnelsonServer\MailBridge\Logs`. RMM use is described
in `deploy/NinjaOne.md`. The scripts' own decisions are tested by
`deploy\tests\Test-DeployLogic.ps1`, which installs nothing and can be run on any computer.

**What the install and upgrade scripts do with what is already there**

| Installed | `Install-MailBridge.ps1` | `Upgrade-MailBridge.ps1` |
| --- | --- | --- |
| Nothing | Installs | Fails (1) unless `-InstallIfMissing` |
| An older version | Upgrades | Upgrades |
| This very package (same ProductCode) | Nothing to do (0); still records `-EntraClientId` | Nothing to do (0) |
| The same version from another build | Replaces it with this build | Replaces it with this build |
| A newer version | Refuses (1) | Nothing to do (0) |

A package built twice at the same version has two different ProductCodes. The MSI treats that as
an upgrade too, so the second build **replaces** the first instead of being registered next to it;
there is never more than one MailBridge in "Installed apps". Give every build you distribute a new
version number all the same: with equal versions nobody can tell from the version which build is
installed. If a computer does have two entries (from a build made before this rule), both scripts
say so and stop; `Uninstall-MailBridge.ps1` removes every registered MailBridge and keeps the
migration state, after which the install works normally.

**Repair** puts back missing or damaged program files, the shortcut, the sign-in entry and the
permissions of the Health folder. It asks a running MailBridge in the installing session to exit
first, and it never touches user data.

## Where things live

| What | Where | Installed by | Removed by uninstall |
| --- | --- | --- | --- |
| Programs: `MailBridge.exe` (command line), `MailBridge.UI.exe`, `MailBridge.Agent.exe`, runtime, `OutlookHelper\x64`, `OutlookHelper\x86`, `licences\`, `docs\` | `C:\Program Files\SnelsonServer\MailBridge\` | setup | Yes |
| Start-menu shortcut (all users) | `C:\ProgramData\Microsoft\Windows\Start Menu\Programs\SnelsonServer MailBridge.lnk` | setup | Yes |
| Start at sign-in | `HKLM\Software\Microsoft\Windows\CurrentVersion\Run`, value `SnelsonServer MailBridge` | setup | Yes |
| Product registration for scripts | `HKLM\Software\SnelsonServer\MailBridge` (`InstallFolder`, `Version`, `HealthDirectory`) | setup | Yes |
| Machine-wide settings: `EntraClientId`, and optionally `UseBroker`, `HealthSnapshots` | the same registry key | `Install-MailBridge.ps1 -EntraClientId`; an administrator | **No** (setup removes only the values it wrote; expected behaviour of Windows Installer, not yet verified on Windows) |
| Health snapshots, one small JSON file per user, rewritten continuously | `C:\ProgramData\SnelsonServer\MailBridge\Health\<DOMAIN_user>.json` | folder: setup; files: each user's agent | Yes |
| Deployment logs | `C:\ProgramData\SnelsonServer\MailBridge\Logs\` | deployment scripts | **No** |
| **Per-user migration state**: `state.db` (what has been copied, ownership of target items, journal), logs, temporary files, sign-in token cache, settings | `C:\Users\<user>\AppData\Local\SnelsonServer\MailBridge\` | the application, on first use | **No – never** |

Setup never reads, writes or deletes anything in a user profile. Install, upgrade, repair and
ordinary uninstall therefore cannot affect migration state.

Health snapshots contain counters, states and timestamps only: no credentials and no message
content. Each user can read and write only their own snapshot; administrators and SYSTEM (the RMM)
can read all of them. The exact permissions are documented in `installer/README.md`.

## Upgrading

Install the newer MSI over the old one (table above). It is a Windows Installer *major upgrade*:
the old version is removed and the new one installed in a single transaction.

**What an upgrade preserves**

* Every user's migration state (`state.db`, journal, settings, token cache, logs): untouched.
  Users stay signed in to Microsoft 365 as far as the token cache allows, and migrations continue
  from where they stopped. Nothing is re-copied because of the upgrade.
* Each user's choice whether MailBridge starts at sign-in (stored with the user's settings).
* Deployment logs.

**What an upgrade replaces or resets**

* All program files, the shortcut and the machine-wide sign-in entry.
* Health snapshot files: removed with the old version and rewritten by each agent within one
  heartbeat of starting. Monitoring may briefly report "not running" (exit code 3).
* The database schema, *by the application, not by setup*: the first time each user's new version
  starts, it applies any new schema migrations to that user's `state.db`. Migrations are
  forward-only and each runs in its own transaction.

**Running instances.** Setup asks MailBridge in the installing session to stop
(`MailBridge.exe --shutdown`) before replacing files. An RMM installs as SYSTEM, which has no
MailBridge of its own, so run this first **as the logged-on user**:

```powershell
& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --shutdown
# 0: the desktop application and the agent have both exited (or neither was running)
# 8: one of them is still running after 30 seconds (add --timeout 120 to wait longer)
```

`--shutdown` stops the whole application for that user, not just the background agent: the
desktop application stops supervising the agent, the agent finishes the item in hand and exits,
the notification-area icon disappears, and the command returns only when both processes have
gone. Nothing restarts until the user signs in again or starts MailBridge from the Start menu.

If MailBridge is still running anywhere (exit code 8, or another signed-in user), nothing is
terminated: the files in use are replaced at the next restart and the result is 3010. Outlook is
never closed. After the upgrade MailBridge starts again at each user's next sign-in, or from the
Start menu.

Recommended practice: back up `state.db` for important migrations before upgrading (copy the
folder `C:\Users\<user>\AppData\Local\SnelsonServer\MailBridge\` while MailBridge is not running).
The backup is what makes a rollback possible.

## Rolling back to the previous version

Downgrading in place is blocked: an older MSI refuses to install over a newer version (msiexec
1603, with a message in the log). To return to the previous version:

1. As each signed-in user: `MailBridge.exe --shutdown` (or have them sign out).
2. Uninstall the current version: `.\deploy\Uninstall-MailBridge.ps1` (migration state is kept).
3. Install the previous version: `.\deploy\Install-MailBridge.ps1 -InstallerPath <previous msi> -Sha256 <its hash>`.

**What happens to the database schema.** The schema is never downgraded. Whether the previous
version can use a user's `state.db` depends on whether the newer version had already upgraded it:

| Situation | Result with the previous version |
| --- | --- |
| The newer version was never started by this user, or it added no schema migration | Works: the database is still at a schema the previous version understands. |
| The newer version started for this user and applied a new schema migration | The previous version **refuses to open the database** and says so ("the migration database is at schema version N, but this build only understands up to M"). It does not modify or delete it. Nothing is lost, but the previous version cannot continue this user's migration. |

In the second case choose one of:

* **Go forwards again** (preferred): reinstall the newer version, or a fixed build of it. The
  database is intact.
* **Restore the backup** of that user's state folder taken before the upgrade, with MailBridge not
  running. Work done after the backup is forgotten by MailBridge; when the migration resumes it
  must recognise the items copied in the meantime by correlation rather than from its records, so
  run a verification (`MailBridge.exe --verify`) afterwards and review the report for duplicates.
* **Do not delete `state.db` to "get going again".** Without it MailBridge no longer knows what it
  copied or which target items it owns; see the warning under "Removing MailBridge".

If the *installation* of an upgrade fails part-way, Windows Installer rolls the machine back to the
previously installed version by itself; no manual rollback is needed and no database has been
touched (the schema only changes when the new version actually runs).

## Computers with several users

* The installation is shared: one copy of the programs for everybody.
* Each user has a separate agent, in their own session, with their own state under their own
  profile and their own health snapshot. Users cannot see each other's state or snapshots.
* MailBridge starts at sign-in only for users who have set it up and left "start at sign-in" on;
  for everybody else it exits immediately.
* Several users may be signed in at once (fast user switching, Remote Desktop Session Host). Each
  runs independently.
* **Upgrades and uninstalls with other users signed in:** setup can only ask the instance in the
  installing session to exit. Other users' sessions are respected: their MailBridge keeps running
  the old version from files that stay in use until they sign out. The upgrade finishes at the next
  restart (exit code 3010). Until then, different users may be on different versions; plan upgrades
  for a time when users are signed out, or have each run `MailBridge.exe --shutdown` first.
* Health monitoring as SYSTEM reports every user's snapshot and the worst state wins. Users who
  are simply signed out show as "not running" (exit code 3); use
  `Get-MailBridgeHealth.ps1 -IgnoreSignedOutUsers` on shared computers.
* Everything that must talk to a user's agent (`--pause`, `--resume`, `--delta`, `--verify`,
  `--export-report`, `--shutdown`) has to run as that user. From SYSTEM there is no interactive
  session, MailBridge returns exit code 3, and Outlook is never automated.

## Removing MailBridge

```powershell
.\deploy\Uninstall-MailBridge.ps1
```

Removes the programs, the shortcut, the sign-in entry and the Health folder. **Keeps every user's
migration state**, so reinstalling later continues where it stopped, and keeps the deployment logs.

Deleting migration state is a separate, deliberate step and is never a side effect of uninstalling:

```powershell
.\deploy\Uninstall-MailBridge.ps1 -RemoveUserData -ConfirmRemoveUserData 'DELETE MIGRATION STATE'
```

Both parameters are required; the confirmation text must match exactly (anything else is exit
code 2 and changes nothing). It deletes `AppData\Local\SnelsonServer\MailBridge` for every local
user profile on the computer, only after a successful uninstall and only when no MailBridge
process is running.

Because the script runs with full privileges inside folders that belong to ordinary users, it
deletes defensively: every folder and file is opened without following links, Windows is asked
where the opened item really is, and it is deleted (through that same open handle) only if that
is exactly the expected place inside the profile. A junction or symbolic link found inside the
state folder is removed as a link; what it points to is never opened. A profile whose state
folder is reached through a link (for example a redirected `AppData\Local`) is refused with an
error and left alone. This needs a small compiled helper (`Add-Type`); where PowerShell may not
compile code (an application control policy, constrained language mode) the script stops before
uninstalling anything and changes nothing. A read-only file in the state folder is deleted on
Windows 10 version 1809 and later; on older systems it is reported and left in place.

To remove the state of **one user** while MailBridge stays installed, run as that user:

```powershell
& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --remove-local-state --confirm "DELETE MIGRATION STATE"
```

It stops MailBridge for that user, signs the user out of Microsoft 365 in MailBridge, and deletes
the state database, the stored source passwords, the cached sign-ins, the temporary files and the
logs. Exported reports are kept. Exit codes: 0 done; 2 wrong or missing confirmation text (nothing
happened); 6 a running agent did not answer (nothing removed); 8 MailBridge did not stop in time;
1 something could not be deleted (the output names it).

> **Warning.** The migration state is MailBridge's record of which messages it has copied and
> which items in the target mailbox it created and owns. Deleting it destroys that ownership and
> duplicate-prevention knowledge. A later migration of the same mailbox starts from nothing and
> must rediscover existing items by correlation, with a higher risk of duplicates. Do it only
> when a migration is finished and signed off, or is being abandoned.
>
> **It never deletes mailbox content.** Nothing in Outlook, in PST files, on the source mail
> server or in Microsoft 365 is removed by uninstalling or by deleting migration state.

To remove the remaining deployment logs by hand after uninstalling:
`Remove-Item 'C:\ProgramData\SnelsonServer\MailBridge' -Recurse` (elevated).

## Troubleshooting

| Symptom | Likely cause and action |
| --- | --- |
| Script exit 1, log shows "SHA-256 mismatch" | The file is not the one the hash belongs to (wrong version, incomplete download, or tampering). Fetch it again; do not bypass the check. |
| msiexec 1603 when installing an older version | Downgrade blocked. See "Rolling back". |
| msiexec 1618 | Another installation is running; the scripts retry five times at one-minute intervals. |
| Exit code 3010 | Files were in use (MailBridge still running for some user). Restart at a convenient time. |
| Script exit 2 | A mistake in the arguments: the first line of output says which. Nothing was changed. |
| "… MailBridge products are registered and there must be exactly one" | Two builds of the same version were installed side by side by an MSI built before same-version upgrades were allowed. Run `Uninstall-MailBridge.ps1` (state is kept), then install again. |
| `MailBridge.exe --shutdown` returns 8 | The application or the agent was still running after the time limit; the message says which. Nothing was terminated. Wait longer with `--timeout`, or accept 3010 from the upgrade. |
| "The safe deletion of user data cannot be prepared on this computer" | `-RemoveUserData` needs to compile a small helper and PowerShell would not (constrained language mode, application control). Nothing was changed. Run the uninstall without `-RemoveUserData`, and remove each user's state with `MailBridge.exe --remove-local-state` beforehand, or by hand afterwards. |
| msiexec 1925 / "insufficient privileges" | Not elevated. |
| MailBridge does not start at sign-in | The user has no configuration yet or disabled start at sign-in (expected), or the Run entry is missing (run a repair). |
| "This build only understands up to schema version M" | An older version is running against a newer database. Install the newer version. |
| Health check reports exit 6 (stale) | The user is signed in but their agent has not reported for over 10 minutes. Ask the user to open MailBridge, or check its log under their `AppData\Local\SnelsonServer\MailBridge`. |
