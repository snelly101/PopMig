# Quick start on a clean machine

Not yet validated on Windows; see [test-matrix.md](test-matrix.md). Commands are exact for the repository
as it stands.

## Download a build from GitHub

Every push is built and tested on a Windows machine by the *Windows validation* workflow. When all of its
steps pass, the run offers the application as an artifact:

1. On GitHub open the repository's **Actions** tab and choose the latest **Windows validation** run with a green tick.
2. Under **Artifacts** download `MailBridge-win-x64-build<number>` (you must be signed in to GitHub).
3. Extract the whole archive to a folder and run `MailBridge.UI.exe`. The folder is self-contained; .NET does
   not need to be installed. Keep the files together.

The build is unsigned (Windows may warn) and artifacts are kept for 30 days. Running from the folder gives no
start at sign-in and no health snapshot for an RMM: those come with the MSI.

The same run also offers the installer, `MailBridge-msi-build<number>`, once the repository owner has accepted
the WiX licence terms by creating the repository variable `MAILBRIDGE_WIX_ACCEPT_EULA` with the value `wix7`
(Settings → Secrets and variables → Actions → Variables; see [../installer/README.md](../installer/README.md),
"WiX licence and maintenance fee"). The MSI is offered only after the run has installed it, upgraded to it and
removed it on the build machine without a problem.

## Build (Windows build PC)

Prerequisites: Windows 10/11 x64, Git, the .NET 10 SDK (10.0.4xx).

```powershell
git clone https://github.com/snelly101/PopMig.git
cd PopMig
.\scripts\build.ps1 -AcceptWixEula          # restore (locked), build, test, publish, MSI; UNSIGNED
# release build: set the signing environment variables described in the script header, then
.\scripts\build.ps1 -Version 1.0.0 -Sign -AcceptWixEula
```

Output: `artifacts\publish\win-x64\` and `artifacts\installer\*.msi`.

On Linux or macOS (no MSI): `scripts/build.sh`. Integration tests need `dovecot-imapd` and `dovecot-pop3d`.

## Install (target PC, elevated PowerShell or NinjaOne as SYSTEM)

```powershell
.\Install-MailBridge.ps1 -InstallerPath .\MailBridge.msi -Sha256 <hash> -EntraClientId <application id>
```

The user then signs in to Windows (or signs out and in again); MailBridge starts in the tray. Detail,
upgrade, rollback and removal: [installation.md](installation.md). RMM: [../deploy/NinjaOne.md](../deploy/NinjaOne.md).

## Configure (as the user, at the PC or by remote control)

1. One-off per tenant: [entra-setup.md](entra-setup.md).
2. **Microsoft 365 Accounts → Add → Sign in**, then **Test**.
3. **Source Accounts → Discover** (Outlook must be open), or add IMAP, POP3 or a PST by hand, then **Test**.
4. **Folder Mappings → New replication set**, add mappings, **Validate**, **Save**.
5. Watch **Dashboard** and **Live Activity**.

## Check from a command line

```powershell
& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --status --json
& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --health-check     ; $LASTEXITCODE
& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --verify --level standard
& "$env:ProgramFiles\SnelsonServer\MailBridge\MailBridge.exe" --export-report pdf --kind verification --out C:\Temp\MailBridge-Reports
```

Exit codes: 0 healthy, 1 error, 2 invalid arguments, 3 not running or no user session, 4 needs attention,
5 sign-in required, 6 stale heartbeat or the agent is not answering, 7 verification discrepancies or not ready
for cutover, 8 asked to stop but still running (`--shutdown`).
