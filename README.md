# SnelsonServer MailBridge

A Windows desktop tool for MSP engineers. It copies mail one way from Classic Outlook, direct IMAP/POP3
accounts and standalone PST files into Microsoft 365 Exchange Online, many folders to many folders, then
keeps watching the source and mirrors the user's filing (moves) until cutover. Everything runs on the
user's computer; there is no backend, no telemetry and no inbound listener. Sources are read-only.

> **Status: not production ready.** The code builds and its tests pass on Linux (including end-to-end runs
> against a real IMAP/POP3 server) and on a real Windows machine (including rendering every screen of the desktop
> application and a smoke test of the published executables). **It has not yet been run with Classic Outlook, a
> real PST, a real Microsoft sign-in or Exchange Online.** The MSI is built by the Windows workflow and has been
> installed, upgraded and removed on its build machine only, never on an engineer's or a customer's PC. Simulated tests are
> not live proof. See [docs/test-matrix.md](docs/test-matrix.md) for what is proven at which level and the live
> steps that remain, and [docs/known-limitations.md](docs/known-limitations.md).

## Current state

Results of 2026-12-10: see the table in [TASKS.md](TASKS.md#test-totals). The whole solution builds with no
errors and no warnings. Every push is built and exercised on Windows by
[.github/workflows/windows-validation.yml](.github/workflows/windows-validation.yml).

## Layout

| Path | Contents |
|---|---|
| `MailBridge.slnx` | Solution |
| `src/MailBridge.Core`, `.Storage`, `.Engine` | Domain, SQLite ledger and migrations, replication engine |
| `src/MailBridge.Connectors.Imap`, `.Outlook`, `.Pst` | Read-only sources |
| `src/MailBridge.OutlookHelper` | x86/x64 helper that attaches to the running Outlook |
| `src/MailBridge.ExchangeOnline`, `src/MailBridge.Auth` | Destination (IMAP APPEND/MOVE with OAuth) and Microsoft sign-in |
| `src/MailBridge.Hosting`, `.Ipc`, `.Agent`, `.Cli` | Per-user agent, named-pipe control channel, `MailBridge.exe` |
| `src/MailBridge.App`, `.App.ViewModels` | WPF desktop application (`MailBridge.UI.exe`) |
| `src/MailBridge.Reporting` | PDF/CSV/JSON reports |
| `tests/` | Unit, synthetic, fault-injection and real-protocol integration tests; `MailBridge.Testing` holds the synthetic fixtures |
| `installer/` | WiX MSI project |
| `scripts/` | `build.ps1` (Windows, full release build), `build.sh` (Linux/macOS, no MSI), `ci/` (Windows validation) |
| `deploy/` | PowerShell and NinjaOne kit, sample health snapshot |
| `samples/` | Redacted sample configuration |
| `Directory.Packages.props`, `packages.lock.json` | Pinned dependencies and lock files |

## Build and test

```bash
scripts/build.sh                 # Linux/macOS: restore (locked), build, test, publish win-x64 layout
dotnet test MailBridge.slnx      # tests only; integration tests need dovecot-imapd and dovecot-pop3d
```

```powershell
.\scripts\build.ps1 -AcceptWixEula     # Windows: the above plus the MSI (unsigned unless -Sign is configured)
```

## Documentation

| Read this | For |
|---|---|
| [docs/quick-start.md](docs/quick-start.md) | Clean-machine build, install and first run, exact commands |
| [docs/walkthrough-opening-scenario.md](docs/walkthrough-opening-scenario.md) | Engineer walkthrough: POP3 in Outlook to Microsoft 365 with filing mirrored |
| [docs/user-guide.md](docs/user-guide.md), [docs/admin-guide.md](docs/admin-guide.md) | Using and administering MailBridge |
| [docs/entra-setup.md](docs/entra-setup.md), [docs/permissions-matrix.md](docs/permissions-matrix.md) | Entra registration, permissions |
| [docs/installation.md](docs/installation.md), [deploy/NinjaOne.md](deploy/NinjaOne.md), [docs/rollback.md](docs/rollback.md) | Deployment, upgrade, rollback, removal |
| [docs/cutover-checklist.md](docs/cutover-checklist.md), [docs/reports.md](docs/reports.md) | Verification, cutover, reports |
| [docs/troubleshooting.md](docs/troubleshooting.md), [docs/known-limitations.md](docs/known-limitations.md) | Problems and limits |
| [docs/architecture.md](docs/architecture.md), [docs/database-schema.md](docs/database-schema.md) | Design decisions and state |
| [docs/compatibility.md](docs/compatibility.md) | Protocol decisions, sources checked, versions |
| [docs/outlook-connector.md](docs/outlook-connector.md), [docs/pst-connector.md](docs/pst-connector.md) | Source connector detail and fidelity |
| [docs/privacy.md](docs/privacy.md), [docs/third-party-licences.md](docs/third-party-licences.md) | Privacy, licences |
| [docs/test-matrix.md](docs/test-matrix.md), [TASKS.md](TASKS.md) | Acceptance gates, results, remaining work |

## Safety rules the code enforces

- Sources are never written to: no send, delete, move, flag or read-state change; POP3 never issues DELE.
- Default policy is Mirror Moves with deletions not propagated. Nothing is ever permanently deleted.
- Only destination messages MailBridge itself uploaded are ever moved; pre-existing and user-changed mail is left alone.
- An interrupted write is inspected before any retry; a move is never emulated by copy-and-delete.
- No tokens, passwords, bodies or attachments are logged; subjects are hidden by default.
