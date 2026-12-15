# Tasks and status

Status at 2026-12-15. **Not production ready.** The code has been reviewed against the specification by
independent audits, the defects they found have been fixed with regression tests, and it has been built and
exercised on a real Windows machine. It has **not** been run with Classic Outlook, a real PST file, a real
Microsoft sign-in or Exchange Online. The MSI is built on GitHub and has been installed, upgraded and removed on the
build machine only. Every item under "Live validation" is open.

**Reported from the field, not a validation gate.** On 2026-12-15 the repository owner installed the MSI of build 22
on their own PC, signed in to Microsoft 365 and started a real Outlook to Microsoft 365 copy (their Dashboard: about
100,000 items found, the first 1,500 copied with no failures, 38 items a minute). That shows sign-in and upload
working once, on one machine. It is not a run of the test matrix: nothing was compared at source and destination,
and no verification has been run. Two defects came out of it and are fixed (see "Done"): an upload cost up to
fourteen IMAP commands where two do, and every Outlook message raised its own warning.

## Test totals

| Project | Linux (Ubuntu 24.04, .NET SDK 10.0.404, Dovecot 2.3.21) | Windows (GitHub-hosted Windows Server 2025, 10.0.26100) | What it exercises |
|---|---|---|---|
| `tests/MailBridge.Tests` | 188 passed | 188 passed | Engine: acceptance, edge cases, fault injection, concurrency, schema upgrade (synthetic accounts) |
| `tests/MailBridge.IntegrationTests` | 62 passed | 22 passed, 40 skipped (need the Linux test server) | Real IMAP/POP3 connectors and destination against Dovecot |
| `tests/MailBridge.Host.Tests` | 144 passed | 144 passed | Agent, control channel, command line, sign-in rules, DPAPI and pipe security (Windows only), licences |
| `tests/MailBridge.App.Tests` | 83 passed | 83 passed | View models against a real in-process agent; static XAML checks |
| `tests/MailBridge.App.UiTests` | not runnable (WPF) | 1 passed (76 screen states) | Renders the real main window: guide, every page, both themes, two sizes |
| `tests/MailBridge.Reporting.Tests` | 72 passed | 72 passed | PDF/CSV/JSON, redaction, formula injection |
| `tests/MailBridge.Pst.Tests` | 68 passed, 2 skipped | 68 passed, 2 skipped | PST connector against a fake reader; the 2 skipped need a real PST |
| `tests/MailBridge.Outlook.Tests` | 119 passed | 119 passed | Outlook connector against a fake helper; on Windows also the real x64 and x86 helper executables without Outlook |
| `deploy/tests/Test-DeployLogic.ps1` | 32 passed, 3 skipped (PowerShell 7.6) | 35 passed (Windows PowerShell 5.1) | Deployment kit decisions, exit codes, health script, link-safe data removal |

Linux total: 736 passed, 2 skipped (2026-12-15). The Windows figures for `App.Tests` and `App.UiTests` are: 83 passed, and the
rendering test passed (first-launch guide, every page in both themes, the new screens, each at 1366×768 and at
1024×640, with no binding error and nothing cut off; 76 states were counted on commit `be0b7e9`). All Windows
figures are from the run on commit `a1f86ed` (2026-12-15, version 0.1.1), in which every step passed, including the
build of the MSI and its installation, upgrade from 0.0.9 and removal.

The Windows run also performs a smoke test of the published application (start, agent, single instance, command
line, reports, health snapshot and script, whole-application shutdown): passing.

## Done

- Engine: replication sets, many-to-many mappings, Copy Only / Mirror Moves / Full Mirror, correlation, journalled
  ledger with reconcile-before-retry, ownership, approvals, lanes, priorities with ageing, per-tenant and per-source
  limits, bounded queues, breakers, verification, cutover check, seven schema versions with upgrade tests.
- Sources: IMAP (parallel downloads), POP3 (session reuse, with and without UIDL), Classic Outlook (helper x86/x64),
  standalone PST. Destination: IMAP APPEND/MOVE with OAuth, restricted to Microsoft 365 hosts, with a consented write test.
- Microsoft sign-in for destinations and for Microsoft-hosted IMAP/POP3 sources; tenant and identity binding.
- Agent, control channel, command line with time limits and documented exit codes 0–8, health snapshot.
- Desktop application: all pages, first-launch guide, cutover wizard, tray, local-state removal.
- Reports, MSI project, build scripts, PowerShell/NinjaOne kit with tests, licence texts, documentation.
- Windows validation workflow (`.github/workflows/windows-validation.yml`).
- 2026-12-15, from the first field report: one `STATUS` and one `APPEND` per uploaded message instead of up to
  fourteen commands (proven on the wire against Dovecot only; Exchange Online is expected to behave the same because
  no new kind of command is sent, but that is not measured); one warning per Outlook source instead of one per
  message, with schema version 7 closing the per-message ones; the notes of one message no longer replace each
  other; the activity list says where the time of each upload went.

## Live validation (open; steps in docs/test-matrix.md)

- [x] MSI build, install, upgrade (state kept), uninstall, data removal only with the confirmation text: passing in
      the Windows workflow since 2026-12-15 (first on commit `8b2fa1e`, last on `a1f86ed`; the repository owner accepted the WiX licence
      terms through the repository variable `MAILBRIDGE_WIX_ACCEPT_EULA`). Unsigned, and on the build machine only.
- [ ] The MSI on a real PC: installed by an RMM as SYSTEM while a user is signed in, start at sign-in after a
      reboot, upgrade and removal there, a second Windows user, SmartScreen with an unsigned package.
- [ ] Microsoft sign-in and IMAP OAuth against a test tenant, with no Outlook profile for the mailbox; the write test there.
- [ ] Classic Outlook, x86 and x64: discovery, history, live mail, copy versus move, rules, offline filing, sleep, reboot.
- [ ] A real PST, including a signed (S/MIME) message; a disconnected PST.
- [ ] Shared mailbox with a delegate; two tenants.
- [ ] By hand in the desktop application: keyboard-only use, drag and drop, 150 % scaling, the Microsoft sign-in window.
- [ ] Certificate sign-in scope; national clouds (hosts are accepted, sign-in authority is worldwide only).

## Open items in the code

- [ ] Speed, next steps if the field figures ask for them (decide from the "reading / waiting / writing" times in the
      activity list, not by guessing): connections of one mailbox do not yet prefer different destination folders, so
      extra connections mostly queue behind the folder that is being written; a destination folder is written by one
      connection at a time; Outlook is read one message at a time.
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
- [ ] Notifications are tray balloons, not Windows toasts. No configuration import.
- [ ] Authenticode signing configuration and certificate; licence review before distribution (the Windows sign-in
      broker component is under Microsoft's own licence terms).
- [ ] Tune Exchange Online concurrency and throttling defaults after live runs.
