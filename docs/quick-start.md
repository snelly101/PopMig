# Quick start on a clean machine

Not yet validated on Windows; see [test-matrix.md](test-matrix.md). Commands are exact for the repository
as it stands.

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
