# Deploying and monitoring MailBridge with an RMM (NinjaOne or any other)

This kit is plain PowerShell 5.1. NinjaOne is used as the worked example, but nothing here needs
NinjaOne: every script takes ordinary parameters, writes ordinary text to standard output and
returns an ordinary exit code, so it works the same way from any RMM, from Intune, from a
scheduled task or from an elevated prompt.

> **Status:** the scripts were written on a Linux build host. They have **not yet been run on
> Windows or inside NinjaOne**. Work through the checklist in `installer/README.md` on a test
> machine before rolling out. NinjaOne menu names below are from memory of the product and may
> differ in your console version; the principles do not depend on them.

## The scripts

| Script | Run as | Purpose | Exit codes |
| --- | --- | --- | --- |
| `Install-MailBridge.ps1` | **SYSTEM** (or administrator) | Silent install from a local path, UNC path or HTTPS URL, with SHA-256 verification | 0 OK, 3010 OK + restart needed, 1 failed, 2 bad arguments |
| `Upgrade-MailBridge.ps1` | **SYSTEM** (or administrator) | Silent upgrade; no-op when already current; never downgrades | as above |
| `Uninstall-MailBridge.ps1` | **SYSTEM** (or administrator) | Silent uninstall; keeps per-user migration state unless deletion is explicitly confirmed | as above |
| `Detect-MailBridge.ps1` | either | Prints the installed version; optional `-MinimumVersion` | 0 present (and new enough), 1 absent/outdated, 2 bad arguments |
| `Get-MailBridgeHealth.ps1` | **SYSTEM** for monitoring; optionally the logged-on user | Reads health snapshots, prints JSON and a one-line summary | 0, 1, 2, 3, 4, 5, 6, 7 (table below) |

Exit code **2 always means the arguments** (a missing or malformed value, a misspelt parameter
name) and that nothing was looked at or changed; it never means something is wrong with the
computer. `tests\Test-DeployLogic.ps1` checks the scripts' decisions without installing anything
and can be run on a technician's own computer after any change to the kit:
`powershell.exe -NoProfile -ExecutionPolicy Bypass -File deploy\tests\Test-DeployLogic.ps1`.

No script takes a password, token or key. Do not add any: there is nothing to authenticate. If
your installer URL contains an access token in its query string, the scripts keep it out of the
logs, but your RMM may still record script parameters; prefer a UNC path or an unauthenticated
internal HTTPS location together with the mandatory SHA-256.

## SYSTEM or logged-on user: which, and why

MailBridge has two halves, and they live in different places:

* The **installation** is per machine (`%ProgramFiles%\SnelsonServer\MailBridge`). Installing,
  upgrading, uninstalling and detecting need administrative rights and no user: run them as
  **SYSTEM**.
* The **migration engine (agent)** runs per user, inside that user's interactive desktop session,
  because it works with *that user's* classic Outlook profile, mail stores and Microsoft 365
  sign-in. It is never a Windows service.

**Outlook automation is never attempted as SYSTEM.** SYSTEM runs in Session 0, which has no
desktop, no user profile and no Outlook profile. Microsoft does not support automating Office
from services or other unattended, non-interactive contexts; Outlook started there has no access
to the user's stores or credentials and can hang on dialogs nobody can see. For that reason:

* `Get-MailBridgeHealth.ps1` run as SYSTEM **only reads files**: the snapshots each user's agent
  writes to `%ProgramData%\SnelsonServer\MailBridge\Health`. It never contacts the agent, never
  starts MailBridge and never touches Outlook. That is exactly what makes it safe to run every
  few minutes from an RMM.
* Anything that must reach a user's running agent (clean shutdown before an upgrade, pause,
  resume, delta pass, verification, report export) must run **as the logged-on user**, because
  the agent only listens to its own user. From SYSTEM those CLI commands return exit code 3
  ("agent not running / no interactive user session").

| Task | Run as | Command |
| --- | --- | --- |
| Install / upgrade / uninstall / detect | SYSTEM | the scripts above |
| Fleet health monitoring | SYSTEM | `Get-MailBridgeHealth.ps1` |
| Clean shutdown before an upgrade | logged-on user | `& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --shutdown` (0 = stopped, 8 = still running) |
| Remove one user's migration state (rare, deliberate) | logged-on user | `MailBridge.exe --remove-local-state --confirm "DELETE MIGRATION STATE"` |
| Restart MailBridge after an upgrade (optional) | logged-on user | `Start-Process "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.UI.exe" -ArgumentList '--startup'` |
| Pause / resume / delta / verify / export report | logged-on user | `MailBridge.exe --pause`, `--resume`, `--delta`, `--verify`, `--export-report` (optionally `--set <id>` / `--mapping <id>`) |
| Detailed status for one user | logged-on user | `MailBridge.exe --status --json` or `Get-MailBridgeHealth.ps1` |

In NinjaOne, the account a script runs under is chosen when the script is added to the library
or when it is run ("Run As": *System* or *Current Logged on User*).

## Setting it up in NinjaOne

### 1. Add the scripts

Administration > Library > Automation > Add > New Script. For each `.ps1`: language *PowerShell*,
operating system *Windows*, architecture *64-bit* (the scripts also work from a 32-bit host
because they open the 64-bit registry view explicitly), and paste the file content unchanged.
Each script is self-contained; none needs another file beside it.

### 2. Make the installer available

Use one of:

* a UNC share readable by computer accounts: `\\fileserver\deploy\SnelsonServer.MailBridge-0.1.0-x64.msi`;
* an internal HTTPS location;
* the RMM's own file-transfer step to place the MSI on disk first, then pass the local path.

Take the SHA-256 from `artifacts/installer/SHA256SUMS.txt` of the build. It is **mandatory for
URL sources** and strongly recommended for the others.

### 3. Install

Run `Install-MailBridge.ps1` as **System** with parameters, for example:

```
-InstallerPath "\\fileserver\deploy\SnelsonServer.MailBridge-0.1.0-x64.msi" -Sha256 "<64 hex characters>"
```

Add `-RequireValidSignature` once you ship signed builds. Treat exit code 3010 as success with a
pending restart (in a NinjaOne policy, do not flag it as a failure; schedule the restart in your
normal maintenance window). The script itself never restarts the computer.

Add `-EntraClientId "<application (client) ID>"` to give every user of the computer the Entra app
registration MailBridge signs in with (`docs/entra-setup.md`). The ID is not a secret. It is
written to `HKLM\SOFTWARE\SnelsonServer\MailBridge\EntraClientId`, and it is written **also when
the package is already installed**, so the same automation can be run again on the whole fleet
just to set or change it. The MSI has no property for it.

The script is safe to run repeatedly: when this very package is already installed it does nothing
(exit 0). A package built again at the same version replaces the installed build rather than
being registered next to it; a newer installed version is never downgraded (exit 1).

After installation, MailBridge starts for each user at their next sign-in (a per-machine Run
entry launches `MailBridge.UI.exe --startup`, which exits immediately for users with no
configuration). To start it at once for the user who is signed in, run the "restart" command from
the table above as *Current Logged on User*.

### 4. Detect (custom field and compliance)

Create a device custom field, for example `mailbridgeVersion` (type *Text*, script access
*Read/Write*). A small wrapper script, run as System on a schedule, stores the detected version:

```powershell
$version = & "$PSScriptRoot\Detect-MailBridge.ps1"    # or paste Detect-MailBridge.ps1 above this block
if ($LASTEXITCODE -eq 0) { Ninja-Property-Set mailbridgeVersion $version }
else { Ninja-Property-Set mailbridgeVersion 'not installed' }
```

`Ninja-Property-Set` is NinjaOne's own command for writing custom fields; other RMMs have an
equivalent. If you paste `Detect-MailBridge.ps1` inline, remove its `exit` statements or call it
as a file so that the wrapper lines still run.

For "is at least version X installed?" use `Detect-MailBridge.ps1 -MinimumVersion 0.2.0` directly
as a detection rule: exit 0 means compliant, exit 1 means install or upgrade is needed.

### 5. Upgrade

Recommended sequence as one automation (or three steps of a scheduled task):

1. *Current Logged on User*: `& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --shutdown`
   Skip when nobody is signed in. The command stops the **whole** application for that user: the
   desktop application stops restarting the agent and exits, the agent finishes the item in hand
   and exits, and the command waits until both processes have gone. Exit codes:
   * **0**: both have exited, or neither was running. Continue.
   * **8**: one of them is still running after 30 seconds (the output says which). Nothing was
     terminated. Either wait longer (`--shutdown --timeout 120`) or continue anyway and accept
     3010 from step 2.
   * **3** is not returned by `--shutdown`; "nothing running" is 0.
2. *System*: `Upgrade-MailBridge.ps1 -InstallerPath ... -Sha256 ...`
3. *Current Logged on User* (optional): start `MailBridge.UI.exe --startup` again. After a
   deliberate shutdown MailBridge stays stopped until this step, the next sign-in, or the user
   opening it from the Start menu.

In a NinjaOne automation, let step 1 succeed on exit codes 0 and 8 so that step 2 always runs.

If step 1 is skipped or returned 8, or other users are signed in on the same computer (fast user switching,
Remote Desktop Session Host), their running instances keep the old binaries loaded. Windows
Installer then schedules the replacement for the next restart and the script returns **3010**.
Nothing is terminated forcibly, Outlook is never closed, and the migration state is unaffected;
the user simply continues on the old version until they sign out or the computer restarts.

Upgrades never touch `%LocalAppData%\SnelsonServer\MailBridge` (the migration state).

### 6. Monitor health

Run `Get-MailBridgeHealth.ps1` as **System** every 10 to 15 minutes (a NinjaOne *Script Result
Condition* in a policy, or a scheduled automation).

| Exit code | Meaning | Suggested handling |
| --- | --- | --- |
| 0 | Healthy | none |
| 1 | General error: a snapshot is unreadable, or the script failed (the output then says at which line) | alert (warning) |
| 2 | Invalid arguments to the script | fix the automation's parameters |
| 3 | Agent not running: the agent was stopped cleanly, nobody is signed in, or there are no snapshots yet | informational: normal when nobody is signed in or the user has not set MailBridge up |
| 4 | Attention needed: the agent's state is `attention` or `error`, or there are errors, conflicts or failed items | ticket for the migration technician |
| 5 | Microsoft 365 sign-in required | ask the user to open MailBridge and sign in |
| 6 | Stale heartbeat: the user is signed in but the agent has not reported for more than 10 minutes | alert: agent hung or crashed |
| 7 | Not ready for cut-over (only with `-RequireCutoverReady`) | use as a gate before cut-over |

One snapshot is judged in the same order as `MailBridge.exe --health-check` judges it, so the
script and the command line never disagree about a user: a snapshot that says `stopped` is "not
running" (3) however old it is; otherwise an old heartbeat is "stale" (6), or 3 when the script
can see that the user is not signed in; otherwise sign-in required (5) outranks attention (4).

When several users have snapshots on one computer, the worst state wins, in the order
1, 6, 5, 4, 3, 7, 0. On shared computers add `-IgnoreSignedOutUsers` so that colleagues who are
merely signed out (stale snapshot, no session: code 3) do not hide a healthy result.

A user's snapshot file is named after the user: `DOMAIN_user.json`, where every character that is
not a letter, a digit, `_`, `-` or `.` is replaced by `_` (`AzureAD\Jane Doe` becomes
`AzureAD_Jane_Doe.json`). The agent and the script apply the same rule, which is what lets the
script find a standard user's own snapshot without being able to list the folder.

Condition setup: *Result code* "not equal to 0" for a general alert, or separate conditions per
code if you want different severities (for example 6 and 1 critical, 4 and 5 warning, 3 ignored).

The output ends with a one-line summary such as:

```
MailBridge health: ATTENTION (exit 4) | users=2 healthy=1 attention=1 signInRequired=0 stale=0 notRunning=0 unreadable=0 | CONTOSO\alice: 3 error(s); 1 conflict(s); 3 failed item(s)
```

To keep it in custom fields (for dashboards and device filters), create `mailbridgeHealth`
(Text) and optionally `mailbridgeHealthJson` (Multi-line), then use a wrapper run as System:

```powershell
$output  = & "$PSScriptRoot\Get-MailBridgeHealth.ps1" -IgnoreSignedOutUsers
$code    = $LASTEXITCODE
$summary = @($output)[-1]                               # the summary is always the last line
$json    = (@($output) | Select-Object -SkipLast 1) -join "`n"
Ninja-Property-Set mailbridgeHealth $summary
Ninja-Property-Set mailbridgeHealthJson $json            # mind the field's size limit on busy shared machines
exit $code
```

The snapshots contain user names, counters and timestamps only: no credentials, no message
subjects, no message content. The JSON is safe to store in the RMM.

### 7. Uninstall

Run `Uninstall-MailBridge.ps1` as **System** with no parameters. Program files, shortcut, Run
entry and the Health directory are removed; **every user's migration state is kept**.

Deleting migration state is deliberately awkward. It needs both
`-RemoveUserData` and `-ConfirmRemoveUserData "DELETE MIGRATION STATE"`; anything else is exit
code 2 and changes nothing. Do not build this into a routine policy. Deleting the state destroys
MailBridge's record of what it has already copied and which target items it owns, so a later
migration of the same mailbox cannot rely on it to prevent duplicates. It never deletes mailbox
content (Outlook data, PST files, the source server and Microsoft 365 are untouched).

Because this step deletes inside user profiles with SYSTEM's rights, it never follows a junction
or symbolic link and deletes only what is really located in
`<profile>\AppData\Local\SnelsonServer\MailBridge` (details in `docs/installation.md`). It needs
a PowerShell that may compile code; under an application control policy or constrained language
mode the script stops before uninstalling anything.

To remove the state of one user only, without uninstalling, run as *Current Logged on User*:
`MailBridge.exe --remove-local-state --confirm "DELETE MIGRATION STATE"`. That also signs the user
out in MailBridge. Exit codes: 0 removed, 2 confirmation text missing or wrong, 6 the agent did
not answer, 8 MailBridge did not stop in time, 1 something could not be deleted.

## Logs

`%ProgramData%\SnelsonServer\MailBridge\Logs` (administrators and SYSTEM only): one script log and
one verbose Windows Installer log per run, named with the UTC time. They are kept on uninstall.
The scripts never log secrets; they have none. `Detect-MailBridge.ps1` and
`Get-MailBridgeHealth.ps1` write no log files.

## Using another RMM

Everything above maps directly: "run as SYSTEM" versus "run as the logged-on user", script
parameters, exit-code conditions and a text custom field. Replace `Ninja-Property-Set` with your
tool's equivalent, or simply alert on the exit code and read the summary line from the captured
output.
