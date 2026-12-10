# Tasks and status

Status at 2026-12-10. **Not production ready.** The code has been reviewed against the specification by
independent audits, the defects they found have been fixed with regression tests, and it has been built and
exercised on a real Windows machine. It has **not** been run with Classic Outlook, a real PST file, a real
Microsoft sign-in or Exchange Online, and the MSI has not been built. Every item under "Live validation" is open.

## Test totals

| Project | Linux (Ubuntu 24.04, .NET SDK 10.0.404, Dovecot 2.3.21) | Windows (GitHub-hosted Windows Server 2025, 10.0.26100) | What it exercises |
|---|---|---|---|
| `tests/MailBridge.Tests` | 176 passed | 176 passed | Engine: acceptance, edge cases, fault injection, concurrency, schema upgrade (synthetic accounts) |
| `tests/MailBridge.IntegrationTests` | 59 passed | 22 passed, 37 skipped (need the Linux test server) | Real IMAP/POP3 connectors and destination against Dovecot |
| `tests/MailBridge.Host.Tests` | 144 passed | 144 passed | Agent, control channel, command line, sign-in rules, DPAPI and pipe security (Windows only), licences |
| `tests/MailBridge.App.Tests` | 83 passed | see note | View models against a real in-process agent; static XAML checks |
| `tests/MailBridge.App.UiTests` | not runnable (WPF) | see note | Renders the real main window: guide, every page, both themes, two sizes |
| `tests/MailBridge.Reporting.Tests` | 72 passed | 72 passed | PDF/CSV/JSON, redaction, formula injection |
| `tests/MailBridge.Pst.Tests` | 68 passed, 2 skipped | 68 passed, 2 skipped | PST connector against a fake reader; the 2 skipped need a real PST |
| `tests/MailBridge.Outlook.Tests` | 118 passed | 118 passed | Outlook connector against a fake helper; on Windows also the real x64 and x86 helper executables without Outlook |
| `deploy/tests/Test-DeployLogic.ps1` | 32 passed, 3 skipped (PowerShell 7.6) | 35 passed (Windows PowerShell 5.1) | Deployment kit decisions, exit codes, health script, link-safe data removal |

Linux total: 720 passed, 2 skipped. Note: the Windows figures are from the run on commit `9d6eb2e`, before the
desktop rework was merged; there `App.Tests` had 42 tests and the rendering test covered 41 states, all passing.
The Windows results for the reworked desktop application are recorded in [docs/test-matrix.md](docs/test-matrix.md).

The Windows run also performs a smoke test of the published application (start, agent, single instance, command
line, reports, health snapshot and script, whole-application shutdown): passing.

## Done

- Engine: replication sets, many-to-many mappings, Copy Only / Mirror Moves / Full Mirror, correlation, journalled
  ledger with reconcile-before-retry, ownership, approvals, lanes, priorities with ageing, per-tenant and per-source
  limits, bounded queues, breakers, verification, cutover check, five schema versions with upgrade tests.
- Sources: IMAP (parallel downloads), POP3 (session reuse, with and without UIDL), Classic Outlook (helper x86/x64),
  standalone PST. Destination: IMAP APPEND/MOVE with OAuth, restricted to Microsoft 365 hosts, with a consented write test.
- Microsoft sign-in for destinations and for Microsoft-hosted IMAP/POP3 sources; tenant and identity binding.
- Agent, control channel, command line with time limits and documented exit codes 0–8, health snapshot.
- Desktop application: all pages, first-launch guide, cutover wizard, tray, local-state removal.
- Reports, MSI project, build scripts, PowerShell/NinjaOne kit with tests, licence texts, documentation.
- Windows validation workflow (`.github/workflows/windows-validation.yml`).

## Live validation (open; steps in docs/test-matrix.md)

- [ ] MSI build, install, upgrade, uninstall. Automated in the Windows workflow but switched off until the
      repository owner accepts the WiX licence terms (repository variable `MAILBRIDGE_WIX_ACCEPT_EULA` = `wix7`).
- [ ] Microsoft sign-in and IMAP OAuth against a test tenant, with no Outlook profile for the mailbox; the write test there.
- [ ] Classic Outlook, x86 and x64: discovery, history, live mail, copy versus move, rules, offline filing, sleep, reboot.
- [ ] A real PST, including a signed (S/MIME) message; a disconnected PST.
- [ ] Shared mailbox with a delegate; two tenants.
- [ ] By hand in the desktop application: keyboard-only use, drag and drop, 150 % scaling, the Microsoft sign-in window.
- [ ] Certificate sign-in scope; national clouds (hosts are accepted, sign-in authority is worldwide only).

## Open items in the code

- [ ] No preview of the individual operations a mapping edit will queue ("expected moves"): the editor shows which
      folders are added, removed or redirected and per-mapping volume estimates; the agent has no planning call.
- [ ] Backfill schedule is one daily window; no weekday schedules.
- [ ] The data folder cannot be moved from the application (shown read-only).
- [ ] The queue cannot always say what holds an operation (a resting account, working hours, battery or metered
      connection are not attributed to individual operations).
- [ ] If the state database cannot be opened, the agent logs the reason and exits; the desktop application only
      shows that MailBridge is not running, and no error snapshot is written for the RMM.
- [ ] Outlook: where several accounts share one data file only each account's Inbox is identified as its delivery
      folder; a folder chosen with "Change Folder" is not detected. All Outlook helper code is untested against Outlook.
- [ ] After an interrupted upload, a copy whose size the server reports differently is treated as not provably
      MailBridge's own, so later moves do not follow it (safe; may be frequent on Exchange Online — measure live).
- [ ] The test mail server fixture uses one certificate-authority name for every run, so two test runs on one
      machine at the same time interfere.
- [ ] Notifications are tray balloons, not Windows toasts. No configuration import.
- [ ] Authenticode signing configuration and certificate; licence review before distribution (the Windows sign-in
      broker component is under Microsoft's own licence terms).
- [ ] Tune Exchange Online concurrency and throttling defaults after live runs.
