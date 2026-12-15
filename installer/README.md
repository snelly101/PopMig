# SnelsonServer MailBridge installer (MSI)

Per-machine, x64 Windows Installer package for *SnelsonServer MailBridge – Microsoft 365 Email
Migration*, authored with WiX Toolset 7 (`WixToolset.Sdk` 7.0.1).

> **Status: built and exercised on a build machine, not yet on a real PC.** The Windows validation
> workflow (`.github/workflows/windows-validation.yml`) parses and tests the scripts under Windows
> PowerShell 5.1, builds the MSI with WiX 7, and installs, upgrades and removes it on its build machine
> with the scripts in `deploy/` (first passing run: 2026-12-15). That machine is a clean server image with
> an elevated, interactive session. Installation by an RMM as SYSTEM, a reboot, a second Windows user and
> an unsigned package meeting SmartScreen have **not** been tried: the checklist under
> [Not yet validated on Windows](#not-yet-validated-on-windows) still applies for those.

## Files

| File | Purpose |
| --- | --- |
| `MailBridge.Installer.wixproj` | SDK-style WiX project: inputs, EULA acceptance, signing hooks |
| `Package.wxs` | The package: directories, harvested files, shortcut, Run entry, Health directory ACL, upgrade and shutdown behaviour |
| `assets/app.ico`, `assets/make-icon.py` | Placeholder icon and the script that generated it (see `assets/README.md`) |
| `../scripts/build.ps1` | Release build on Windows (publish, sign, MSI, checksums, manifest) |
| `../scripts/build.sh` | Linux/macOS/CI build of the same publish layout, without the MSI |
| `../scripts/publish-projects.txt` | The one list of projects that make up the product (read by both build scripts) |
| `../deploy/` | PowerShell deployment kit for RMM tools |

## Building

Prerequisites on the Windows build agent: the .NET SDK pinned in `global.json` (10.0.404); network
access to nuget.org for the first restore (the WiX SDK and `WixToolset.Util.wixext` 7.0.1 are
NuGet packages); for signing, `signtool.exe` from the Windows SDK. WiX itself needs no separate
installation.

```powershell
# whole release build: restore (locked), build, test, publish, MSI, checksums, manifest
.\scripts\build.ps1 -AcceptWixEula

# signed release build
$env:MAILBRIDGE_SIGN_CERT_THUMBPRINT = '<SHA-1 thumbprint of the certificate in the certificate store>'
.\scripts\build.ps1 -Version 0.2.0 -Sign -AcceptWixEula

# MSI only, from an existing publish layout
dotnet build installer\MailBridge.Installer.wixproj -c Release `
    -p:MailBridgePublishDir=C:\src\MailBridge\artifacts\publish\win-x64 -p:Version=0.1.0 -p:AcceptEula=wix7
```

Outputs: `artifacts\installer\SnelsonServer.MailBridge-<version>-x64.msi`, `SHA256SUMS.txt` and
`build-manifest.json` (version, commit, timestamps, SHA-256 of the MSI and of every published file).

### MSBuild properties

| Property | Meaning | Default |
| --- | --- | --- |
| `MailBridgePublishDir` | Root of the self-contained publish layout to package | `artifacts\publish\win-x64` |
| `Version` / `ProductVersion` | MSI ProductVersion (`major.minor.build`; Windows Installer ignores a fourth field) | `<Version>` in `Directory.Build.props` |
| `AcceptEula` | `wix7` to accept the WiX OSMF EULA for this build | empty (see below) |
| `MailBridgeSign` | `true` to sign the MSI | not set |
| `SignToolPath`, `CertificateThumbprint`, `TrustedSigningDlibPath`, `TrustedSigningMetadataPath`, `SignTimestampUrl` | Signing configuration (see [Code signing](#code-signing)) | from `MAILBRIDGE_*` environment variables |

The input property is deliberately called `MailBridgePublishDir`, not `PublishDir`: `PublishDir`
is a well-known MSBuild property that SDKs give default values to, which would silently point the
harvest at the wrong directory.

The installer project opts out of the repository's central package management and lock file
(`ManagePackageVersionsCentrally=false`, `RestorePackagesWithLockFile=false`) because
`Directory.Packages.props` does not list WiX packages; it pins `WixToolset.Sdk/7.0.1` and
`WixToolset.Util.wixext [7.0.1]` exactly instead. If you want a lock file for the installer too,
add the WiX packages to `Directory.Packages.props` and remove the two opt-outs.

## What the package does

**Installs** (per machine, elevated):

* Everything found in the publish layout, recursively, to `%ProgramFiles%\SnelsonServer\MailBridge\`:
  `MailBridge.exe` (CLI), `MailBridge.UI.exe`, `MailBridge.Agent.exe`, their runtime files,
  `OutlookHelper\x64\` and `OutlookHelper\x86\` (each self-contained), `licences\`, `docs\`.
  The files are *harvested* (`<Files Include="!(bindpath.Publish)\**">`), so new or renamed runtime
  files never need manual authoring. Only `MailBridge.UI.exe` is authored by hand, because the
  shortcut and the Run entry need a stable reference to it.
* Start-menu shortcut "SnelsonServer MailBridge" (all users) to `MailBridge.UI.exe`.
* Sign-in autostart for every user:
  `HKLM\Software\Microsoft\Windows\CurrentVersion\Run`, value `SnelsonServer MailBridge` =
  `"<install folder>\MailBridge.UI.exe" --startup`. The application exits at once for users with no
  configuration or with start-at-sign-in disabled.
* `HKLM\Software\SnelsonServer\MailBridge` with `InstallFolder`, `Version` and `HealthDirectory`
  (read by the deployment scripts; no secrets, no user data).
* `%ProgramData%\SnelsonServer\MailBridge\` and `...\Health\` with the ACLs described below.
* Add/Remove Programs entry: publisher SnelsonServer, icon, help/about/update links. **The links
  are placeholders (`https://example.invalid/...`): replace them in `Package.wxs` before release.**

**Does not install or do:** no Windows service, nothing that runs as SYSTEM after setup, no
scheduled task, no Outlook add-in, no firewall rule, no telemetry. The agent runs per user in the
interactive session only. The package never reads or writes any user profile.

**Never touched by install, upgrade, repair or uninstall:** `%LocalAppData%\SnelsonServer\MailBridge\`
of every user (state.db, logs, temporary files, token cache). The package contains no reference
to that location, so this holds by construction rather than by a condition that could be wrong.

A custom install folder (`INSTALLFOLDER=...` on the msiexec command line) is technically accepted
by Windows Installer but is **not supported**: scripts and documentation assume the standard path.

### Health directory permissions (exact SDDL and reasons)

Applied declaratively through the Windows Installer `MsiLockPermissionsEx` table (WiX core
`PermissionEx Sddl="..."` under `CreateFolder`; needs Windows Installer 5.0, present on every
supported Windows version). No custom action is involved.

`%ProgramData%\SnelsonServer\MailBridge\Health`:

```
O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OIIO;FA;;;CO)(A;;0x1000a2;;;AU)
```

| Part | Meaning | Why |
| --- | --- | --- |
| `O:BA` | Owner: Administrators | A standard user who created the folder before installation must not remain its owner (an owner can rewrite the ACL). |
| `D:P` | Protected DACL | Blocks the ACEs normally inherited from `%ProgramData%`, which would let every user read every file. |
| `(A;OICI;FA;;;SY)` | SYSTEM: full control, folder and files | The RMM health check runs as SYSTEM and must read every snapshot. |
| `(A;OICI;FA;;;BA)` | Administrators: full control, folder and files | Support staff. |
| `(A;OIIO;FA;;;CO)` | CREATOR OWNER: full control, inherit-only, files only | Each user receives full control of exactly the files that user creates. |
| `(A;;0x1000a2;;;AU)` | Authenticated Users, this folder only, not inherited: `FILE_ADD_FILE` (0x2), `FILE_TRAVERSE` (0x20), `FILE_READ_ATTRIBUTES` (0x80), `SYNCHRONIZE` (0x100000) | Enough to create a snapshot (and the temporary file used for the atomic replace), to open a file by its exact name and to test that the folder exists. |

Deliberately **not** granted to users: `FILE_LIST_DIRECTORY` (other users' snapshot names cannot
be enumerated), `FILE_ADD_SUBDIRECTORY`, `FILE_DELETE_CHILD` (files owned by others cannot be
deleted or replaced), `WRITE_DAC`, `WRITE_OWNER`.

Net effect: a user can create, read, overwrite, rename and delete **only their own** snapshot
files; they cannot list, read or alter anybody else's. The agent's atomic write (create a
temporary file in the same folder, then rename over `<DOMAIN_user>.json`) needs only
`FILE_ADD_FILE` on the folder plus the creator's rights on its own two files.

`%ProgramData%\SnelsonServer\MailBridge` (parent):

```
O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;0x1200a9;;;BU)
```

SYSTEM and Administrators full control (inherited); Users read-and-execute on this folder only, so
they can traverse to `Health`, while the `Logs` folder created by the deployment scripts inherits
administrators-only access.

Consequences and residual risks (accepted, documented):

* **Requirement on the agent:** it must open its snapshot by exact name and must not enumerate
  the folder. As a standard user `Get-ChildItem` on the Health folder fails by design.
* **File-name squatting:** because any user may create files, user A can create a file named like
  user B's snapshot before B's agent first runs. A cannot read B's data, but B's agent would then
  be unable to write its snapshot (and A's file would pose as B's). `Get-MailBridgeHealth.ps1`
  therefore checks that each snapshot file is owned by the user it describes (or by
  SYSTEM/Administrators) and reports a mismatch as exit code 4. The agent should treat "access
  denied on my own snapshot" as an error worth surfacing.
* **Pre-created parent folders:** `%ProgramData%\SnelsonServer` (the company folder, possibly
  shared with other SnelsonServer products) is created if absent but its ACL is left alone. If a
  standard user created it before installation, that user stays its owner and could rename the
  product folder beneath it. The product and Health folders themselves are re-owned and re-ACLed
  at every install and repair. Existing files below them are not re-ACLed.
* The owner of a file can always change that file's ACL; a user could therefore open up *their
  own* snapshot to others. Snapshots hold no credentials or message content.

### Upgrades

`MajorUpgrade` with the fixed UpgradeCode `{19773C68-79B3-4114-BB1C-D00F22EA6F50}` (**never change
it**; the deployment scripts and RMM detection use it too). Every build gets a new ProductCode,
so installing a build over an older one, or over another build of the same version, is a major
upgrade.

* **No downgrades.** A lower version refuses to install over a higher one (msiexec fails with
  1603; the log shows the downgrade message). Reason: a newer version may already have upgraded
  the local database schema. See `docs/installation.md` for rollback.
* **The same version built again replaces the installed build**
  (`AllowSameVersionUpgrades="yes"`). Without that, Windows Installer treats two builds with equal
  versions and different ProductCodes as unrelated products and registers both: two entries in
  "Installed apps", two sets of the same files, and an uninstall that removes only one of them.
  The consequences of the setting:
  * every MSI build shows one validation warning, **ICE61** ("This product should remove only
    older versions of itself. The Maximum version is not less than the current product."). It is
    expected. Do not suppress it by changing the setting back;
  * Windows Installer compares only `major.minor.build`. A fourth field would make an *older*
    build with a higher fourth field look "the same" and be accepted as an upgrade in either
    direction, so `scripts\build.ps1` and `scripts/build.sh` refuse any version that is not
    exactly three numeric fields;
  * installing the **very same package** again (same ProductCode) is still not an upgrade:
    Windows Installer enters maintenance mode; use repair. The deployment scripts recognise this
    case and do nothing;
  * give every build that leaves the build machine a new version all the same. Equal versions
    replace each other correctly, but nobody can tell from "0.1.0" which build is installed.
* **Scheduling:** `afterInstallInitialize`. The old version is removed inside the same
  transaction, so if the new version fails to install, Windows Installer rolls back to the old one.
* **Preserved:** all per-user state (never referenced by the package). **Not preserved:** the
  health snapshot files, which are deleted with the old version and rewritten by each running
  agent at its next heartbeat; expect a monitoring gap of a few minutes (exit code 3) after an
  upgrade when nobody restarts their agent.
* Known Windows Installer caveat: with early removal of the old version, a file whose *version
  number decreases* between two releases can end up missing. Self-contained .NET runtime files
  and NuGet dependencies normally only move forwards. If a dependency ever has to be downgraded,
  test the upgrade path specifically (acceptance gate 2 below) or bump the dependency forwards.

### Asking running instances to exit (and what is never done)

Replacing binaries needs MailBridge to release them. The package does this in the gentlest
order and never terminates anything:

1. **`MailBridge.exe --shutdown`** (custom action `RequestCleanShutdown`, immediate, before
   `InstallValidate`, only when a version is already installed, result ignored). It runs with the
   identity and in the session of whoever started msiexec and stops the whole application for
   that user: the desktop application is signalled (through a per-user, per-session event that
   only that user can set) to stop restarting the agent, to ask it to stop and to exit, the agent
   is asked directly as well, and the command waits until both processes have gone. Exit code 0:
   both exited, or neither was running. Exit code 8: one is still running after the time limit
   (30 seconds). The custom action ignores the result either way; a process that is still there
   is left to steps 2 and 3.
2. **`util:CloseApplication`** for `MailBridge.UI.exe` as a fallback: standard end-of-session
   messages (`WM_QUERYENDSESSION`/`WM_ENDSESSION`), 20-second wait, no reboot prompt, **no
   `TerminateProcess`**. `WM_CLOSE` is not used because closing the window only minimises
   MailBridge to the notification area.
3. **Windows Installer / Restart Manager** default behaviour for anything still holding files:
   in a silent installation the files are scheduled for replacement at the next restart and
   msiexec returns **3010**. The deployment scripts always pass `/norestart REBOOT=ReallySuppress`,
   so the computer never restarts on its own.

**Outlook is never closed, signalled or automated.** Restart Manager only considers processes
that hold files being replaced, and Outlook loads nothing from the MailBridge folder (the helper
is a separate process, not an add-in). To switch Restart Manager off entirely, add
`MSIRESTARTMANAGERCONTROL=Disable` to the msiexec command line.

Limitations (by design; documented in `docs/installation.md` and `deploy/NinjaOne.md`):

* **Installing as SYSTEM (every RMM):** step 1 runs in Session 0 and reaches nobody. Run
  `MailBridge.exe --shutdown` as the logged-on user first.
* **Other signed-in users** (fast user switching, Remote Desktop Session Host): their sessions are
  respected. Their instances keep running on the old binaries, which stay in use until they sign
  out; replacement completes at the next restart (3010). The on-disk state can therefore be mixed
  until then, which is another reason the applications must tolerate a newer database schema
  conservatively.
* **An elevated installer started under a different administrator account** (over-the-shoulder
  UAC) runs step 1 as that administrator, not as the desktop user.
* `MailBridge.exe --shutdown` limits its own waiting time to 30 seconds (every command-line call
  has a time limit), which matters because Windows Installer waits for it. A brief console window
  may flash during an interactive (non-silent) upgrade.
* The agent exits when asked by `--shutdown`, and the desktop application does not start it
  again after a deliberate stop (it does after a crash); `util:CloseApplication` only covers the
  UI process, because a windowless agent cannot receive window messages.
* After an upgrade nothing restarts MailBridge automatically (starting it from SYSTEM would be
  wrong). It starts at each user's next sign-in, from the Start menu, or from an RMM step run as
  the logged-on user.

### Uninstall

Removes: program files, shortcut, Run entry, the `HKLM\Software\SnelsonServer\MailBridge` values
the package wrote (`InstallFolder`, `Version`, `HealthDirectory`), every file in the Health
directory and the Health directory itself. Leaves: every user's
`%LocalAppData%\SnelsonServer\MailBridge` (always), `%ProgramData%\SnelsonServer\MailBridge\Logs`
(deployment logs), and the machine-wide settings that are not part of the package
(`EntraClientId`, written by `Install-MailBridge.ps1 -EntraClientId`, and the optional `UseBroker`
and `HealthSnapshots`). The package has **no property for the Entra client ID**: it is set by the
install script or by your own tooling, in the registry, and nowhere else machine-wide.

Deleting migration state is only possible through
`deploy\Uninstall-MailBridge.ps1 -RemoveUserData -ConfirmRemoveUserData 'DELETE MIGRATION STATE'`
(every profile; never follows a junction or symbolic link; see `docs/installation.md`) or, for one
user, `MailBridge.exe --remove-local-state --confirm "DELETE MIGRATION STATE"`. It is never a side
effect of uninstalling.

## Code signing

### Unsigned builds (the default) and their limitations

Without `-Sign` nothing is signed, and both the WiX build and `build.ps1` print an "UNSIGNED
BUILD" warning. Consequences:

* The UAC prompt for an interactive install shows **"Unknown publisher"**.
* Microsoft Defender **SmartScreen** may block the downloaded MSI ("Windows protected your PC")
  and browsers may warn; files copied from the internet carry the mark-of-the-web.
* Application-control policies (WDAC, AppLocker publisher rules, some EDR products) cannot trust
  the binaries by publisher and may block the executables, especially the per-user agent and the
  Outlook helper.
* Nobody can verify that the MSI is the one the MSP built, other than through the SHA-256 in
  `SHA256SUMS.txt` (the deployment scripts verify it when given `-Sha256`).

Silent installation by an RMM as SYSTEM does not show SmartScreen, so unsigned builds are usable
on test machines. Do not distribute unsigned builds to customers.

### Signing hooks

No certificate, private key or password is, or may be, stored in this repository or passed on a
command line. Configuration comes from environment variables (or the equally named MSBuild
properties) on the build agent:

| Environment variable | MSBuild property | Meaning |
| --- | --- | --- |
| `MAILBRIDGE_SIGNTOOL_PATH` | `SignToolPath` | Path to `signtool.exe` (default: on `PATH`) |
| `MAILBRIDGE_SIGN_TIMESTAMP_URL` | `SignTimestampUrl` | RFC 3161 timestamp server (defaults: `http://timestamp.digicert.com`; for Trusted Signing `http://timestamp.acs.microsoft.com`) |
| `MAILBRIDGE_SIGN_CERT_THUMBPRINT` | `CertificateThumbprint` | **Certificate-store signing:** SHA-1 thumbprint of a code-signing certificate whose private key is in the Windows certificate store, on a hardware token or in an HSM reachable through a CSP/KSP |
| `MAILBRIDGE_TRUSTED_SIGNING_DLIB` | `TrustedSigningDlibPath` | **Azure Trusted Signing:** path to `Azure.CodeSigning.Dlib.dll` |
| `MAILBRIDGE_TRUSTED_SIGNING_METADATA` | `TrustedSigningMetadataPath` | Azure Trusted Signing: path to `metadata.json` (endpoint, account name, certificate profile). Azure credentials come from the standard Azure identity environment (managed identity, workload identity, or `AZURE_CLIENT_ID`/`AZURE_TENANT_ID`/... in the CI secret store), never from this repository |

Behaviour:

* `build.ps1` without `-Sign`: nothing is signed; visible warnings.
* `build.ps1 -Sign` with a configured identity: `MailBridge*.exe` and `MailBridge*.dll` in the
  publish layout are signed (SHA-256, timestamped) *before* packaging; the MSI is signed by the
  `SignMsi` target in the project (enabled through the WiX SDK's `SignOutput` property); the
  script then checks the MSI signature is valid before writing checksums.
* `build.ps1 -Sign` without a configured identity: the build **fails**. An explicit request to
  sign is never silently skipped.
* The .NET runtime files in the layout are already signed by Microsoft and are left alone.

Timestamping contacts the timestamp server during signing; this is the only network access of
the signing step.

## WiX licence and maintenance fee

Summary of `docs/compatibility.md` section 10 (researched 2026-12-06; re-checked against the WiX
documentation on 2026-12-07). **This is a decision for the business, not for the build script.**

* **Source licence:** WiX is released under the Microsoft Reciprocal License (MS-RL). MS-RL
  applies to the WiX toolset itself; the conventional reading is that it does not apply to the MSI
  packages WiX produces (that reading was not confirmed from a fetched page).
* **Open Source Maintenance Fee (OSMF):** using the official WiX *binary releases* (the NuGet
  packages this project restores) requires adherence to the OSMF EULA. The fee applies to users who
  use WiX as part of revenue-generating activity **and** have annual gross revenue of US$10,000 or
  more; below that threshold users are exempt. It is paid by sponsoring the `wixtoolset`
  organisation on GitHub and is described as a monthly fee. **The amount was not retrieved.** The
  EULA states the fee "is not a license fee" and that non-payment "may result in suspending access
  to the Binary Release".
* MailBridge is a commercial product used by an MSP, so unless the publisher's annual gross revenue
  is under US$10,000 the fee applies.
* **Enforcement in WiX v7:** the build must explicitly accept the EULA (EULA id `wix7`), with
  `<AcceptEula>wix7</AcceptEula>` in the project, `-acceptEula wix7` on `wix.exe`, or once per
  user and machine with `wix eula accept wix7`. What exactly an unaccepted build does (error or
  warning) is not confirmed.

**How this repository handles it:** acceptance is *not* hard-coded in the committed project,
because committing `<AcceptEula>wix7</AcceptEula>` would assert acceptance on behalf of whoever
builds. Acceptance is an explicit act by the builder, any one of:

* `.\scripts\build.ps1 -AcceptWixEula` (passes `-p:AcceptEula=wix7`);
* `MAILBRIDGE_WIX_ACCEPT_EULA=wix7` in the build agent's environment;
* `dotnet build ... -p:AcceptEula=wix7`;
* `wix eula accept wix7` once for the build account.

If the business prefers the acceptance to live in the project file, add
`<AcceptEula>wix7</AcceptEula>` to the first `PropertyGroup` of `MailBridge.Installer.wixproj`.

Options if the fee is not acceptable (none researched in depth; see `docs/compatibility.md`):
pay the fee (simplest); compile WiX from source under MS-RL (explicitly permitted, with a
build-maintenance burden); stay on WiX v5 or earlier (pre-dates the fee but is out of community
support); or use another installer technology (MSIX, Inno Setup, NSIS, Advanced Installer), which
would mean rewriting this directory.

## Validation performed

On the Linux authoring host, 2026-12-07:

| Check | Result |
| --- | --- |
| `Package.wxs`, `MailBridge.Installer.wixproj`: XML well-formedness (`python3 -c "import xml.dom.minidom,sys; xml.dom.minidom.parse(sys.argv[1])" <file>`) | Passed |
| WiX element and attribute names checked against the current WiX documentation (`Package`, `MajorUpgrade`, `StandardDirectory` ids, `Files`/`Exclude`, core `PermissionEx`, `util:CloseApplication`, `BindPath`/`BindName`, `InstallerPlatform`, `SignOutput`/`SignMsi`, `AcceptEula`) | Read, not compiled |
| `scripts/build.sh`: `bash -n` | Passed |
| `scripts/build.sh --skip-publish` (restore in locked mode, build, test of the projects that exist today) | Passed: 5 projects built, 5 tests passed |
| `scripts/build.sh` (full) | Stops, as designed, with a clear message listing the product projects that do not exist yet |
| `assets/app.ico` | Recognised by `file(1)` and opened by Pillow |
| `deploy/sample-health.json` | Parsed as JSON |
| PowerShell scripts (`scripts/build.ps1`, `deploy/*.ps1`) | On 2026-12-07: not parsed by PowerShell. Superseded by the rows below. |

On the Linux authoring host, 2026-12-09, after the audit changes (same-version upgrades, the
`--shutdown` text, the deployment scripts, the licence texts):

| Check | Result |
| --- | --- |
| `Package.wxs`: XML well-formedness (`xmllint --noout`) | Passed |
| `MajorUpgrade/@AllowSameVersionUpgrades` and its consequences (inclusive upper bound, ICE61, only three version fields compared) checked against the WiX documentation of `MajorUpgrade` | Read, not compiled |
| Every `.ps1` under `deploy\` and `scripts\`: parsed by PowerShell 7.6; no PowerShell-7-only syntax (ternary, `??`, `?.`, `&&`, `\|\|`); pure ASCII; PSScriptAnalyzer warnings and errors | Passed (one accepted analyser warning: the scripts' own `Write-Log` function has the name of a cmdlet that exists in PowerShell 6.1 and later) |
| `deploy/tests/Test-DeployLogic.ps1` under PowerShell 7.6 | 32 passed, 0 failed, 3 skipped (the three tests of the deletion of user data need Windows) |
| The C# embedded in `Uninstall-MailBridge.ps1` (handle-based deletion) compiled with C# 5 language rules, which is what `Add-Type` uses in Windows PowerShell 5.1 | Compiled without warnings; **never executed** (it calls Windows APIs) |
| `scripts/build.sh --skip-tests` | Passed: publish layout produced, 14 licence texts and the list in `licences/` |

Not done at all, by the author: WiX compilation, ICE validation, any installation, any execution
of a script under Windows PowerShell 5.1, any deletion of user data, signing.

## Not yet validated on Windows

Run these on a clean Windows 11 x64 test machine (ideally a VM with a snapshot), in order.
`$msi` is the built package; commands are for an **elevated** PowerShell prompt unless stated.

### 0. Tooling

```powershell
# every PowerShell file parses under Windows PowerShell 5.1
Get-ChildItem .\scripts\*.ps1, .\deploy\*.ps1 | ForEach-Object {
    $errors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile($_.FullName, [ref]$null, [ref]$errors)
    '{0}: {1} parse error(s)' -f $_.Name, @($errors).Count
}
# the kit's own tests, under Windows PowerShell 5.1 (not pwsh): every test must pass, none skipped
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\deploy\tests\Test-DeployLogic.ps1; "exit code: $LASTEXITCODE"   # expect 0
# a mistake in the arguments is exit code 2 for every script
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\deploy\Install-MailBridge.ps1 -Bogus 1; "exit code: $LASTEXITCODE"   # expect 2
# the release build, including WiX compilation and ICE validation
.\scripts\build.ps1 -AcceptWixEula
$msi = (Get-ChildItem .\artifacts\installer\*.msi).FullName
Get-ChildItem .\artifacts\publish\win-x64\licences                    # the list and every licence text it names
```

`Test-DeployLogic.ps1` includes the only tests of the deletion of user data
(`-RemoveUserData`): a junction inside a state folder must be removed as a link with its target
intact, and a state folder reached through a junction must be refused. They have never run; if
one fails, do not use `-RemoveUserData` until it is fixed.

Expect one **ICE61** warning from the MSI build ("This product should remove only older versions
of itself"): it is the documented consequence of `AllowSameVersionUpgrades="yes"` and not a
defect. Any other ICE warning or error is new information.

Expect to confirm or fix: the WiX v7 schema details that could only be read, not compiled (in
particular `Files`/`Exclude` patterns, the shortcut nested in `File`, `PermissionEx` with an
owner in the SDDL, the `util:CloseApplication` attributes, whether the SDK needs the empty
`SignCabs` target, and where the SDK writes the MSI); ICE warnings; that locked-mode restore
works for the `win-x64`/`win-x86` runtime identifiers (each product project needs
`RuntimeIdentifiers` reflected in its `packages.lock.json`); that three self-contained
applications published into one folder do not overwrite each other's files with different content.

### 1. Silent installation

```powershell
$hash = (Get-FileHash $msi -Algorithm SHA256).Hash
.\deploy\Install-MailBridge.ps1 -InstallerPath $msi -Sha256 $hash; "exit code: $LASTEXITCODE"      # expect 0
.\deploy\Detect-MailBridge.ps1; "exit code: $LASTEXITCODE"                                           # expect the version and 0
# equivalent raw command:
#   msiexec /i "<path>.msi" /qn /norestart REBOOT=ReallySuppress /l*v "%TEMP%\mailbridge-install.log"

Get-ChildItem "$env:ProgramFiles\SnelsonServer\MailBridge" | Select-Object Name
Test-Path "$env:ProgramFiles\SnelsonServer\MailBridge\OutlookHelper\x64\MailBridge.OutlookHelper.exe"
Test-Path "$env:ProgramFiles\SnelsonServer\MailBridge\OutlookHelper\x86\MailBridge.OutlookHelper.exe"
Get-ItemProperty 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run' | Select-Object 'SnelsonServer MailBridge'
Test-Path "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\SnelsonServer MailBridge.lnk"
(Get-Acl "$env:ProgramData\SnelsonServer\MailBridge\Health").Sddl      # compare with the SDDL documented above
(Get-Acl "$env:ProgramData\SnelsonServer\MailBridge").Sddl
```

Then, as **two different standard users** (A and B), prove the Health ACL:

```powershell
$h = "$env:ProgramData\SnelsonServer\MailBridge\Health"
'{}' | Set-Content "$h\$($env:USERDOMAIN)_$($env:USERNAME).json"      # A and B: must succeed
Get-Content "$h\$($env:USERDOMAIN)_$($env:USERNAME).json"             # A and B: must succeed
Get-ChildItem $h                                                       # A and B: must FAIL (access denied)
Get-Content "$h\<DOMAIN>_<other user>.json"                            # must FAIL (access denied)
Remove-Item "$h\<DOMAIN>_<other user>.json"                            # must FAIL (access denied)
```

The Entra client ID, which the script must record even when there is nothing to install:

```powershell
.\deploy\Install-MailBridge.ps1 -InstallerPath $msi -Sha256 $hash -EntraClientId '0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0'; "exit code: $LASTEXITCODE"
# expect "already installed. Nothing to do", "Entra application (client) ID recorded", and 0
Get-ItemProperty 'HKLM:\SOFTWARE\SnelsonServer\MailBridge' | Select-Object EntraClientId   # as a standard user too: must be readable
.\deploy\Install-MailBridge.ps1 -InstallerPath $msi -EntraClientId 'not-a-guid'; "exit code: $LASTEXITCODE"       # expect 2
```

Also sign out and in again: MailBridge should start through the Run entry (and exit at once for a
user with no configuration). Check the unsigned-build experience (UAC "Unknown publisher") once
interactively: `msiexec /i "<path>.msi"`.

### 2. Upgrade preserving state

```powershell
# with version N installed and a user who has real migration state:
$state = "$env:LOCALAPPDATA\SnelsonServer\MailBridge"                  # run as that user
Get-ChildItem $state -Recurse -File | Get-FileHash | Export-Clixml "$env:TEMP\state-before.xml"

.\scripts\build.ps1 -Version 0.1.1 -AcceptWixEula                      # build N+1
& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --shutdown; "exit code: $LASTEXITCODE"   # as the user; expect 0
.\deploy\Upgrade-MailBridge.ps1 -InstallerPath $msi -Sha256 (Get-FileHash $msi).Hash; "exit code: $LASTEXITCODE"   # expect 0
.\deploy\Detect-MailBridge.ps1 -MinimumVersion 0.1.1; "exit code: $LASTEXITCODE"                        # expect 0.1.1 and 0

# as the user, before starting MailBridge again: state files must be byte-identical
$before = Import-Clixml "$env:TEMP\state-before.xml"
Compare-Object $before (Get-ChildItem $state -Recurse -File | Get-FileHash) -Property Path, Hash       # expect no output
```

The same version built twice must never leave two products behind:

```powershell
.\scripts\build.ps1 -Version 0.1.1 -AcceptWixEula; Copy-Item $msi "$env:TEMP\build-a.msi"   # build A
.\scripts\build.ps1 -Version 0.1.1 -AcceptWixEula; Copy-Item $msi "$env:TEMP\build-b.msi"   # build B: same version, new ProductCode
.\deploy\Install-MailBridge.ps1 -InstallerPath "$env:TEMP\build-a.msi"; "exit code: $LASTEXITCODE"   # expect 0
.\deploy\Install-MailBridge.ps1 -InstallerPath "$env:TEMP\build-b.msi"; "exit code: $LASTEXITCODE"   # expect 0 and "replaces it"
.\deploy\Install-MailBridge.ps1 -InstallerPath "$env:TEMP\build-b.msi"; "exit code: $LASTEXITCODE"   # expect 0 and "Nothing to do"
.\deploy\Upgrade-MailBridge.ps1 -InstallerPath "$env:TEMP\build-a.msi"; "exit code: $LASTEXITCODE"   # expect 0: A replaces B again
@(Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' |
    Where-Object { $_.GetValue('DisplayName') -eq 'SnelsonServer MailBridge' }).Count                # expect 1 after every step
```

Repeat the second step with plain `msiexec /i build-b.msi /qn` to prove the package itself, not
only the script, replaces build A.

Also verify: only one "SnelsonServer MailBridge" entry in Add/Remove Programs; installing the
*older* MSI over the newer one fails (msiexec 1603, downgrade message in the log) and leaves the
newer version intact; an upgrade with another user still signed in and running MailBridge returns
3010, does not disturb that user's session and completes after a restart; a deliberately broken
upgrade (for example cancel it, or make the folder read-only) rolls back to version N; after the
upgrade the application opens the existing database and continues without re-copying.

### 3. Repair

```powershell
Remove-Item "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.Agent.exe"            # break the installation
Remove-ItemProperty 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'SnelsonServer MailBridge'
$code = (Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' |
    Where-Object { $_.GetValue('DisplayName') -eq 'SnelsonServer MailBridge' }).PSChildName     # the {ProductCode}
Start-Process msiexec.exe -ArgumentList "/fa $code /qn /norestart REBOOT=ReallySuppress /l*v `"$env:TEMP\mailbridge-repair.log`"" -Wait -PassThru |
    Select-Object ExitCode                                                                # expect 0
Test-Path "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.Agent.exe"               # expect True
Get-ItemProperty 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run' | Select-Object 'SnelsonServer MailBridge'
```

Confirm per-user state is unchanged (same hash comparison as in gate 2) and that the Health ACL
is still as documented.

### 4. Removal

```powershell
.\deploy\Uninstall-MailBridge.ps1; "exit code: $LASTEXITCODE"                              # expect 0 (3010 if files were in use)
.\deploy\Detect-MailBridge.ps1; "exit code: $LASTEXITCODE"                                 # expect NotInstalled and 1
Test-Path "$env:ProgramFiles\SnelsonServer\MailBridge"                                     # expect False
Test-Path "$env:ProgramData\SnelsonServer\MailBridge\Health"                               # expect False
Get-ItemProperty 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run' | Select-Object 'SnelsonServer MailBridge'   # expect an error or empty
Test-Path "C:\Users\<user>\AppData\Local\SnelsonServer\MailBridge\state.db"                # expect True: state is KEPT

# the guarded data removal
.\deploy\Uninstall-MailBridge.ps1 -RemoveUserData; "exit code: $LASTEXITCODE"              # expect 2, nothing deleted
.\deploy\Uninstall-MailBridge.ps1 -RemoveUserData -ConfirmRemoveUserData 'delete migration state'; "exit code: $LASTEXITCODE"   # expect 2 (case-sensitive)
.\deploy\Uninstall-MailBridge.ps1 -RemoveUserData -ConfirmRemoveUserData 'DELETE MIGRATION STATE'; "exit code: $LASTEXITCODE"   # expect 0
Test-Path "C:\Users\<user>\AppData\Local\SnelsonServer\MailBridge"                         # expect False
```

Before the last of those commands, as a standard test user, plant a link inside that user's state
folder and confirm afterwards that its target survived (this is the audit finding the
handle-based deletion exists for):

```powershell
New-Item -ItemType Directory C:\Victim | Out-Null; 'keep' | Set-Content C:\Victim\keep.txt        # elevated, once
cmd /c mklink /J "$env:LOCALAPPDATA\SnelsonServer\MailBridge\spool\link" C:\Victim                # as the test user
# ... run the confirmed -RemoveUserData as SYSTEM or elevated ...
Get-Content C:\Victim\keep.txt                                                                    # expect "keep"
```

Also run the confirmed removal once where PowerShell may not compile code (a test machine with an
application control policy, or a session switched to constrained language mode): expect exit
code 1 and **nothing** uninstalled. What matters is that the script stops before it changes
anything; the scripts of this kit are not meant to work in constrained language mode.

The removal by one user, with MailBridge installed and running for that user:

```powershell
& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --remove-local-state; "exit code: $LASTEXITCODE"                                     # expect the warning and 2
& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --remove-local-state --confirm "DELETE MIGRATION STATE"; "exit code: $LASTEXITCODE"   # expect 0
Get-ChildItem "$env:LOCALAPPDATA\SnelsonServer\MailBridge"                                         # expect only reports\ and ui-state.json
Get-Process MailBridge.UI, MailBridge.Agent -ErrorAction SilentlyContinue                          # expect nothing
```

Then reinstall version N and confirm (when state was kept) that MailBridge resumes from the
existing database.

### 5. Stale-heartbeat detection

```powershell
$h = "$env:ProgramData\SnelsonServer\MailBridge\Health"
$me = "$env:USERDOMAIN\$env:USERNAME"                       # a user who is signed in at the console
$file = "$h\$($env:USERDOMAIN)_$($env:USERNAME).json"
$snapshot = Get-Content .\deploy\sample-health.json -Raw | ConvertFrom-Json
$snapshot.user = $me; $snapshot.errors = 0; $snapshot.conflicts = 0; $snapshot.progress.failed = 0

$snapshot.heartbeat = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')                 # fresh
$snapshot | ConvertTo-Json | Set-Content $file -Encoding UTF8
.\deploy\Get-MailBridgeHealth.ps1 -SummaryOnly; "exit code: $LASTEXITCODE"                 # expect OK, 0

$snapshot.heartbeat = [DateTime]::UtcNow.AddMinutes(-11).ToString('yyyy-MM-ddTHH:mm:ssZ') # 11 minutes old
$snapshot | ConvertTo-Json | Set-Content $file -Encoding UTF8
.\deploy\Get-MailBridgeHealth.ps1 -SummaryOnly; "exit code: $LASTEXITCODE"                 # expect STALE, 6

$snapshot.user = "$env:USERDOMAIN\nobody-signed-in"                                        # stale and not signed in
$snapshot | ConvertTo-Json | Set-Content "$h\$($env:USERDOMAIN)_nobody-signed-in.json" -Encoding UTF8
Remove-Item $file
.\deploy\Get-MailBridgeHealth.ps1 -SummaryOnly; "exit code: $LASTEXITCODE"                 # expect NOT_RUNNING, 3
```

Repeat the SYSTEM case for real (`psexec -s powershell.exe -File ...` or an RMM task), test
`authRequired = true` (expect 5), `errors = 2` (expect 4), a truncated file (expect 1), and the
real thing: stop a user's agent with Task Manager while the user stays signed in and confirm the
RMM shows exit code 6 within 10 to 15 minutes. Also compare with the CLI:
`MailBridge.exe --health-check --json` as the user and `--health-check --all-users --json` elevated.

### 6. Clean shutdown

```powershell
# as the logged-on user, with the UI and agent running
Get-Process MailBridge.UI, MailBridge.Agent
& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --shutdown; "exit code: $LASTEXITCODE"   # expect 0
Get-Process MailBridge.UI, MailBridge.Agent -ErrorAction SilentlyContinue                              # expect nothing
& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --shutdown; "exit code: $LASTEXITCODE"   # not running: expect 0
Get-Process OUTLOOK -ErrorAction SilentlyContinue                                                       # Outlook must still be running
Start-Sleep -Seconds 60; Get-Process MailBridge.Agent -ErrorAction SilentlyContinue                     # still nothing: a deliberate stop is not undone
```

The opposite case, and the time limit:

```powershell
# start MailBridge again, then end only the agent, as a crash would
Stop-Process -Name MailBridge.Agent -Force
Start-Sleep -Seconds 20; Get-Process MailBridge.Agent                                                   # expect it back: the application restarted it
# with a dialog open in the application (for example the Exit confirmation), so that it cannot exit at once
& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --shutdown --timeout 5; "exit code: $LASTEXITCODE"   # expect 8 and a line naming what still runs
# from another user's session on the same computer
& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --shutdown; "exit code: $LASTEXITCODE"   # expect 0 and "not running"; the first user's MailBridge must be unaffected
```

The last case proves that the per-user signal really is per user: the named event and the named
mutex are created for the current user and session only.

Then the installer paths, each time starting with MailBridge running mid-migration and Outlook open:

1. interactive upgrade started by the desktop user (`msiexec /i "<newer>.msi" /l*v log.txt`):
   the log shows `RequestCleanShutdown`, MailBridge exits, no restart is requested, Outlook stays open;
2. the same with `/qn` from an elevated prompt of the same user;
3. upgrade as SYSTEM without the user-side shutdown: expect exit 3010, MailBridge and Outlook
   untouched, old version still running; after sign-out/sign-in or restart the new version runs;
4. after each case start MailBridge again and confirm the migration continues from its journal
   with no duplicates and no lost items (state consistency after a requested shutdown is the
   application's contract; this gate proves the installer honours it).

## Deviations from the brief (deliberate; change them if you disagree)

* `<AcceptEula>wix7</AcceptEula>` is not committed; acceptance is an explicit build-time act
  (reasons and the one-line alternative are under [WiX licence and maintenance fee](#wix-licence-and-maintenance-fee)).
* The publish-directory property is `MailBridgePublishDir`, not `PublishDir` (name clash with MSBuild).
* `build.ps1` has one extra switch, `-AcceptWixEula`; `build.sh` has `--skip-publish`.
* Health snapshots do not survive an upgrade (they are removed with the old version and rewritten
  within one heartbeat). Keeping them would need a custom action; the declarative approach was
  preferred.
* Users cannot list the Health directory (stricter than "may create files and read/write only
  their own" strictly requires), so the agent must open its snapshot by name.
