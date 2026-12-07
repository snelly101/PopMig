# Tasks and status

Status at 2026-12-07. **Not production ready**: every item under "Live validation" is open.

## Test totals

`scripts/build.sh` on Ubuntu 24.04, .NET SDK 10.0.404, Dovecot 2.3.21: locked restore, build (0 errors),
tests, self-contained publish of `MailBridge.exe`, `MailBridge.UI.exe`, `MailBridge.Agent.exe` and the
x64 and x86 Outlook helpers into `artifacts/publish/win-x64`.

| Project | Passed | Failed | Skipped | What it exercises |
|---|---|---|---|---|
| `tests/MailBridge.Tests` | 61 | 0 | 0 | Engine acceptance, edge cases, fault injection (synthetic accounts); benchmark is opt-in |
| `tests/MailBridge.IntegrationTests` | 11 | 0 | 0 | Real IMAP/POP3 connectors and destination against Dovecot |
| `tests/MailBridge.Host.Tests` | 15 | 0 | 0 | Agent, pipe, CLI, health snapshot, redaction |
| `tests/MailBridge.App.Tests` | 41 | 0 | 0 | View models against a real in-process agent; static XAML checks |
| `tests/MailBridge.Reporting.Tests` | 69 | 0 | 0 | PDF/CSV/JSON, redaction, formula injection |
| `tests/MailBridge.Pst.Tests` | 56 | 0 | 2 | PST connector against a fake reader; the 2 skipped need a real PST |
| `tests/MailBridge.Outlook.Tests` | 82 | 0 | 0 | Outlook connector against a fake helper |
| **Total** | **335** | **0** | **2** | |

One Host test (`Agent_migrates_in_the_background_and_the_command_line_controls_it`) is timing-based and was
seen to fail once in seven runs in one environment; cause not yet established.

## Done (code and tests on Linux)

- Engine: replication sets, many-to-many mappings, Copy Only / Mirror Moves / Full Mirror, correlation,
  journalled ledger, reconcile-before-retry, ownership, approvals, lanes, breakers, verification, cutover check.
- Sources: IMAP, POP3, Classic Outlook (helper x86/x64), standalone PST. Destination: IMAP APPEND/MOVE with OAuth.
- Microsoft sign-in (MSAL, broker or system browser, DPAPI cache, tenant/identity binding, optional certificate).
- Agent, named-pipe API, CLI with documented exit codes, health snapshot.
- WPF application: all pages, tray, first-launch guide, cutover wizard (never rendered; see below).
- Reports, MSI project, build scripts, PowerShell/NinjaOne kit, documentation set.

## Live validation (open; steps in docs/test-matrix.md)

- [ ] L0 Build and test on Windows; build the MSI
- [ ] L1 Silent install; agent and tray start at sign-in
- [ ] L2 Microsoft sign-in and IMAP OAuth against a test tenant, with no Outlook profile for the mailbox
- [ ] L3–L5 Outlook POP3 profile: history, live mail, copy versus move, rule, offline filing
- [ ] L6 Real PST; disconnected PST
- [ ] L7 Shared mailbox with a delegate; L8 two tenants
- [ ] L9 Outlook x86 and x64; lock, sleep, reboot
- [ ] L10 Kill/restart, upgrade, RMM health as SYSTEM, uninstall
- [ ] L11 UI: render every page, themes, 1366×768, DPI, keyboard, tray, drag and drop, responsiveness under load
- [ ] L12 Certificate sign-in scope

## Known open items in the code

- [ ] POP3 without UIDL has no test (no server available without it).
- [ ] No configuration import; export is for records and support only.
- [ ] Notifications are tray balloons, not Windows toasts.
- [ ] `EngineSettings.PerSourceConcurrency` and `Mapping.DiscoverNewChildren` are stored but not yet acted on.
- [ ] Removing a replication set keeps its tracking rows locally (evidence); there is no purge command.
- [ ] IMAP disabled, missing shared-mailbox access and Conditional Access all surface as "sign-in required"; telling them apart needs live responses.
- [ ] The CLI has no switches for approvals, conflicts or the safety stop (desktop application only).
- [ ] Registry values `UseBroker` and `HealthSnapshots` are read but not written by the installer.
- [ ] Authenticode signing configuration and certificate; licence review before distribution.
- [ ] Tune Exchange Online concurrency and throttling defaults after live runs.
