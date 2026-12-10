# Administrator guide

For the MSP engineer or administrator who installs, configures and looks after *SnelsonServer
MailBridge – Microsoft 365 Email Migration*. It describes what the code in this repository does.

> **Validation status.** Development and testing were done on Linux with synthetic accounts and a
> local Dovecot IMAP/POP3 server. **Nothing has been validated on Windows, with Classic Outlook or
> against Exchange Online.** The installer and deployment scripts have not been run on Windows.
> Treat every Windows-, Outlook- and Microsoft 365-specific statement as designed behaviour that
> still needs a live test (see [compatibility.md](compatibility.md),
> [outlook-connector.md](outlook-connector.md) §11, [pst-connector.md](pst-connector.md) §7 and
> `installer/README.md`).
>
> **Desktop application.** `MailBridge.UI.exe` is built from `src/MailBridge.App`. What this guide
> says about how it starts, supervises the agent and stops was checked against that code; like the
> rest, it has not been exercised on Windows.

Related documents: [installation.md](installation.md) · [permissions-matrix.md](permissions-matrix.md) ·
[privacy.md](privacy.md) · [troubleshooting.md](troubleshooting.md) · [rollback.md](rollback.md) ·
[cutover-checklist.md](cutover-checklist.md) · [database-schema.md](database-schema.md) ·
[reports.md](reports.md) · `deploy/NinjaOne.md`

## 1. What is installed, and where

### Processes

| Program | Role | Runs as |
| --- | --- | --- |
| `MailBridge.UI.exe` | Desktop application; started at sign-in with `--startup` by the machine-wide Run entry and from the Start menu. Performs the interactive Microsoft 365 sign-in, starts the agent and starts it again if it stops unexpectedly. | The signed-in user |
| `MailBridge.Agent.exe` | Per-user background agent. Owns the state database and the migration engine, serves the local control channel, writes the health snapshot. No window. | The signed-in user, in their interactive session |
| `MailBridge.exe` | Command line for engineers and RMM tools. Talks to the agent of the user it runs as, or reads health snapshots. | Whoever starts it |
| `OutlookHelper\x64\MailBridge.OutlookHelper.exe`, `OutlookHelper\x86\…` | Child process of the agent; the only process that talks to Classic Outlook. The build matching Outlook's bitness is used. Attaches to a running Outlook; never starts it. | The signed-in user |

The agent refuses to run without an interactive session or as SYSTEM (exit code 3), and allows
one instance per Windows user (a second start exits with 0). Agent exit codes: `0` stopped
normally or already running, `1` failed to start (reason in the log), `3` no interactive session.
MailBridge is never installed as a Windows service.

### Machine-wide locations (written by setup or the deployment scripts)

| What | Where |
| --- | --- |
| Programs, runtime, `OutlookHelper\x64`, `OutlookHelper\x86`, `licences\`, `docs\` | `%ProgramFiles%\SnelsonServer\MailBridge\` |
| Start-menu shortcut (all users) | `%ProgramData%\Microsoft\Windows\Start Menu\Programs\SnelsonServer MailBridge.lnk` |
| Health snapshots, one JSON file per user | `%ProgramData%\SnelsonServer\MailBridge\Health\<DOMAIN_user>.json` |
| Deployment script and msiexec logs | `%ProgramData%\SnelsonServer\MailBridge\Logs\` |
| Machine-wide settings | Registry only (below). There is no machine-wide configuration file. |

The agent writes a health snapshot only if the `Health` folder already exists; it never creates
it. The folder and its permissions come from the installer (see
[permissions-matrix.md](permissions-matrix.md)).

### Registry

| Key and value | Written by | Read by | Meaning |
| --- | --- | --- | --- |
| `HKLM\Software\Microsoft\Windows\CurrentVersion\Run` → `SnelsonServer MailBridge` | MSI | Windows | `"…\MailBridge.UI.exe" --startup` for every user at sign-in |
| `HKLM\Software\SnelsonServer\MailBridge` → `InstallFolder`, `Version`, `HealthDirectory` | MSI | deployment scripts | Product facts for detection and health scripts |
| `HKLM\Software\SnelsonServer\MailBridge` → `EntraClientId` (string, GUID) | `Install-MailBridge.ps1 -EntraClientId` (also when the package is already installed, so the script can be run again just to set it) | agent | Application (client) id of the Entra app registration. Not a secret. |
| `HKLM\Software\SnelsonServer\MailBridge` → `UseBroker` (DWORD) | an administrator, by hand or policy | agent | `0` = use the system browser instead of the Windows account broker. Default: broker on. |
| `HKLM\Software\SnelsonServer\MailBridge` → `HealthSnapshots` (DWORD) | an administrator, by hand or policy | agent | `0` = no health snapshots on this computer. Default: on. |

These three values are the whole machine-wide configuration. They live in the registry because
every user can read that key and only administrators can write it; the 64-bit view is used. The
MSI has no property for the client id: use the install script, or write the value with your own
tooling. A user can override the client id for themselves (agent API `signin.set`, stored in the
state database under the meta key `entraClientId`; audited), and one mailbox or source account can
carry its own in its setting `clientId`. The order is: account setting, user override, machine value.

### Per-user data: `%LocalAppData%\SnelsonServer\MailBridge\`

Created by the agent on first start. Setup never reads or writes it.

| Item | Purpose |
| --- | --- |
| `state.db` (plus SQLite's `state.db-wal` and `state.db-shm` while open) | The migration state: configuration, tracked source items, destination bindings and ownership, operation ledger and write journal, conflicts, issues, activity, audit, verification results. See [database-schema.md](database-schema.md). No message content. |
| `secrets\` | Source-account passwords, one DPAPI-protected `.bin` file each (current-user scope). |
| `identity\` | Microsoft sign-in token cache (`identity.cache`), DPAPI-protected by the MSAL cache helper. |
| `logs\` | `mailbridge-yyyyMMdd.log`, one per day, pruned after 14 days. |
| `spool\` | Temporary message files (`*.tmp`) while a message is in transit or being fingerprinted. Deleted on close; leftovers are deleted at the next agent start. |
| `reports\` | Default folder for exported reports. |
| `ui-state.json` | The desktop application's own preferences (window, start at sign-in). No account data. |

The environment variables `MAILBRIDGE_DATA` and `MAILBRIDGE_MACHINE_DATA` override the per-user
and machine data folders (intended for testing).

## 2. How it starts and runs

* Per machine, the Run entry starts `MailBridge.UI.exe --startup` at each sign-in. Started that
  way, the application exits at once for a user who has no `state.db` yet or has switched "start
  at sign-in" off; otherwise it starts the agent and stays in the notification area.
* The desktop application supervises the agent: if the agent process ends unexpectedly it is
  started again and the application reconnects. A deliberate stop is different, see
  [section 12](#12-stopping-mailbridge-backup-and-moving-a-job-to-another-computer).
* The agent opens `state.db`, applies schema migrations, recovers from an unclean stop (below),
  starts the engine, opens the control channel and writes the health snapshot every 30 seconds.
* Control channel: a named pipe `SnelsonServer.MailBridge.<user SID>`, access for the current
  user only, network clients explicitly denied. One JSON document per line.
* Two named kernel objects exist per user, both restricted to that user and that session: a mutex
  held by the agent while it runs (`SnelsonServer.MailBridge.Agent.<user key>`; this is what makes
  a second agent exit) and an event the desktop application waits on
  (`SnelsonServer.MailBridge.UI.Shutdown.<user key>`; `MailBridge.exe --shutdown` sets it).
  `<user key>` is the name the health snapshot file has.
* The engine runs a scheduler loop (scan sources, correlate, housekeeping) and, per destination
  mailbox, `PerMailboxConcurrency` write workers.

**Recovery at every start.** Temporary files are removed; any operation that was mid-write is
marked *Uncertain* and will be inspected at the destination before any retry; the database
integrity check runs (failure raises the `database-integrity` error); and if the last heartbeat
is older than the larger of 180 seconds and three poll intervals, a *monitoring gap* is recorded
and every folder is flagged for a complete rescan.

**Source access is read-only.** IMAP folders are opened with EXAMINE and content is fetched with
BODY.PEEK; POP3 uses only UIDL, LIST, TOP and RETR and never DELE; the PST file is opened with
read access only; the Outlook helper assigns no property and calls no save, move or delete. See
[permissions-matrix.md](permissions-matrix.md).

**Destination writes.** Only IMAP APPEND, folder creation for missing path segments, server-side
UID MOVE of copies MailBridge itself created, and (when switched on) STORE of the read and
flagged state on those copies. EXPUNGE is never issued and there is no copy-and-delete fallback.

**Destination write test (optional, with consent).** The one thing that writes to a mailbox
outside migration itself. On request, and only when the request carries explicit consent, the
agent creates a dedicated folder (default `MailBridge Test`), stores a small test message in it
and checks what the migration relies on: folder creation, upload, whether the server returns the
new message's identity, whether flags, the received date and the bytes are preserved, whether
flags can be changed and whether a server-side move works, plus the size limit and quota the
server reports. The folder may not be the Inbox, a special folder, or a folder that a mapping
writes to (or one above or below such a folder). The result is stored with the mailbox, shown in
the application and in reports ("Write test: …"), and the run is audited as
`target.write-probe`. The test folder and its message are left in the mailbox for the engineer to
look at and remove.

## 3. Replication policies and change switches

A *replication set* is one independent target branch. Within a set each source folder resolves
to at most one destination folder. To copy one folder to several destinations, use several sets.

| Policy | Behaviour |
| --- | --- |
| `CopyOnly` | Existing destination copies stay where they are. If a source message moves to another mapped folder, the old copy is retained and a fresh copy is uploaded to the new location. |
| `MirrorMoves` (default) | A proven source move between mapped folders is followed by a server-side move of the owned destination copy. Deletions are never propagated. |
| `FullMirror` | As Mirror Moves, plus soft deletion (move to Deleted Items) of owned copies whose source has gone, only after the grace period **and** an approved batch, and only if the `deletionHandling` switch is on. Saving a set with this policy requires a reason. |

| Switch (`switches.*`) | Default | Effect in the engine |
| --- | --- | --- |
| `itemMoves` | **on** | With a policy other than Copy Only: follow proven moves. Off: behaves like Copy Only for moves. |
| `folderRenames` | off | A renamed source folder whose destination path changes: on (and policy not Copy Only) proposes a *folder restructure* approval that moves owned items one by one; the destination folder itself is never renamed. Off: an informational `folder-renamed` issue; existing copies stay, new mail goes to the new path. |
| `readState` | off | Changes of the source read state are applied to owned destination copies. |
| `flags` | off | Changes of the source flagged state are applied to owned destination copies. |
| `categories` | off | Stored and printed in reports. **No engine behaviour depends on it** in the current code. |
| `deletionHandling` | off | Required, together with Full Mirror, before soft deletions are even proposed. |

A move is only followed inside one mailbox. If the new source folder maps to a different mailbox,
a new copy is uploaded there, the old copy is retained and a `CrossMailboxMove` conflict informs
the engineer. Copies that already existed at the destination (matched, not created) and copies
someone has moved or changed in Microsoft 365 are never moved, re-created or deleted.

## 4. History modes

Set per mapping (`history`), together with `monitor`.

| Mode | Behaviour |
| --- | --- |
| `FullHistory` (default) | Everything in scope is copied; with `monitor` on, new mail is copied continuously afterwards. |
| `NewMailOnly` | The first complete scan fixes a baseline. Items present then (received before the baseline) are tracked but not uploaded (disposition *Baseline*); later arrivals are copied. |
| `HistoricalOnly` | One bounded snapshot. Items that appear after the first complete inventory are not uploaded (disposition *AfterSnapshot*) and the folder is not polled again unless a delta is requested. |
| `DateRange` | Only items whose received date (or, failing that, Date header) falls inside `rangeFrom`–`rangeTo` inclusive, interpreted in `timeZoneId` (empty = the device's local zone). Others get disposition *OutsideDateRange*. At least one bound is required. |

`monitor: false` on any mode behaves like a snapshot after the first inventory. Old mail moved
between mapped folders keeps its baseline/after-snapshot status; it does not become new mail.

## 5. Duplicate policies

Set per mapping (`duplicates`). Before each upload the destination folder is indexed (header
metadata only) and searched for messages with the same header fingerprint that no other tracked
item has claimed.

| Policy | Behaviour |
| --- | --- |
| `SkipExisting` (default) | A match is recorded as *matched existing* and nothing is uploaded. |
| `Strict` | Each candidate is downloaded and its decoded content fingerprint compared; only an identical message is skipped. |
| `ReviewUncertain` | As Skip Existing, but when the source message has no Message-ID the upload is blocked and an `UncertainMatch` conflict is raised. See the note in [troubleshooting.md](troubleshooting.md#6-conflicts). |
| `CopyAll` | No matching; every distinct source occurrence is uploaded. Still safe against retries. |

A matched-existing message is never moved, flagged or soft-deleted by MailBridge.

## 6. Approvals

Nothing in this list happens without an explicit decision, which needs a reason and is audited.

| Approval kind | Raised when | Approve | Reject |
| --- | --- | --- | --- |
| `bulk-move` | **More than** `bulkChangeThreshold` moves (default 500) are recognised in a set within `bulkChangeWindowSeconds` (default 900, a sliding window, so a mass move seen over several passes is still caught) | The blocked moves are queued | The moves are cancelled; copies stay where they are |
| `folder-restructure` | A source folder was renamed, the destination path changes, `folderRenames` is on and owned copies exist | Owned copies are moved one by one to the new path | Copies stay in the old destination folder |
| `soft-delete` | Full Mirror + `deletionHandling`: owned copies whose source left every mapped folder at least `softDeleteGraceHours` ago (default 72). Proposed only when, since the message left, every account of the set has been reachable and every folder the set covers has been listed completely, the message was found in none of them, and it was not found in the account's folders outside the selection either (a message moved out of the selection, including into the source's own Deleted Items, is not a deletion). POP3 sources and folders that can no longer be read never lead to a proposal | Copies are moved to Deleted Items (recoverable) | Nothing is removed |

A soft deletion is withdrawn automatically if the source message is present again when the
operation runs, and is not performed while the safety stop is engaged.

## 7. Safety stop, pause and resume

| Control | Scope | What stops | What continues |
| --- | --- | --- | --- |
| **Safety stop** (`settings.safetyStop`, API `control.safetyStop`) | Whole agent | **Every write to Microsoft 365**: uploads, folder creation, moves, read/flag changes and soft deletions are held back (re-checked every 60 seconds) until the stop is released. | Source scanning, classification, verification reads, status and the health snapshot, so the engineer keeps seeing what *would* happen. It is not a pause: sources are still read. |
| **Pause – everything** (`--pause`) | Whole agent | Source scanning, every destination write, soft-delete proposals, the daily reconciliation. | Classification of already recorded observations (database only), status, health snapshot. |
| **Pause – set** (`--pause --set ID`) | One replication set | Scanning on behalf of that set, its correlation, its queued operations. | Other sets. |
| **Pause – mapping** (`--pause --mapping ID`) | One mapping | Scanning on behalf of that mapping; its uploads and moves are deferred. | Other mappings. |
| **Disable a set** (`enabled: false`, saved through the application) | One replication set | As a set pause, and the set is left out of verification. | Other sets. |

`--resume` with the same scope undoes a pause. The safety stop has no CLI switch; it is engaged
and released in the application (or through the agent API) and both are audited. Use it when
something at the destination looks wrong and nothing more must be written there while you find
out why; held-back operations stay queued and continue when it is released. While paused, source
changes are not observed; after resuming, run a delta (`--delta`) before relying on the status.
The health state of a globally paused agent is `paused`.

## 8. Settings reference

### Engine settings (`settings.get` / `settings.set`; stored in `state.db`)

| Field | Default | Meaning |
| --- | --- | --- |
| `incrementalPollSeconds` | 60 | Minimum interval between cheap polls of a folder. |
| `folderDiscoverySeconds` | 300 | Interval between folder-tree discoveries per source account. |
| `lightReconcileSeconds` | 900 | A folder is listed completely at least this often. Twice this value (or five poll intervals, if larger) is also the limit after which source scans count as "not current". |
| `fullReconcileSeconds` | 86400 | Interval of the full reconciliation: every folder re-listed and a Standard verification run. Also prunes the activity log. |
| `maxAttempts` | 8 | Attempts before an operation with a temporary error becomes *Failed* (`retries-exhausted`). |
| `backoffBaseSeconds` | 15 | Base of the exponential, jittered retry delay. |
| `backoffMaxSeconds` | 1800 | Upper limit of the retry delay. |
| `perMailboxConcurrency` | 2 | Parallel write connections per destination mailbox (clamped to 1–8). |
| `perSourceConcurrency` | 2 | **Not used by the current code**: message fetches are serialised per source account. |
| `bandwidthBytesPerSecond` | 0 | Upload rate limit shared by all uploads; 0 = unlimited. |
| `liveBurst` | 4 | After this many consecutive live/move operations one historical operation is taken, so backfill is not starved. |
| `circuitBreakerFailures` | 5 | Consecutive failures that open an account's circuit breaker. |
| `circuitBreakerCooldownSeconds` | 120 | How long an open breaker blocks that account (also the default throttling pause). |
| `minFreeDiskBytes` | 536870912 (512 MiB) | Uploads wait when the drive holding the spool folder has less free space. |
| `logSubjects` | false | Store message subjects in the state database and show them in the queue and activity views. See [privacy.md](privacy.md). |
| `activityRetentionDays` | 30 | Age at which activity rows are deleted (minimum 1). |
| `pauseOnBattery` | false | Hold back historical backfill on battery. New mail and moves continue. |
| `pauseOnMetered` | false | Hold back historical backfill on a metered connection. |
| `backfillHours` | `""` | `HH:mm-HH:mm` local window in which backfill may run (may span midnight); empty or malformed = always. |
| `startAtSignIn` | true | Stored for the desktop application. Not read by the agent, engine or CLI. |
| `notifications` | false | Stored for the desktop application. Not read by the agent, engine or CLI. |
| `theme` | `"System"` | Stored for the desktop application. |
| `safetyStop` | false | See section 7. |
| `healthSnapshotEnabled` | true | Per-user switch for the health snapshot (the machine-wide `HealthSnapshots` value must also allow it). |

### Replication set

| Field | Default | Meaning |
| --- | --- | --- |
| `id`, `name` | – | Identifier (generated when empty) and display name (required). |
| `policy` | `MirrorMoves` | Section 3. |
| `switches` | `itemMoves` on, others off | Section 3. |
| `enabled` | true | Section 7. |
| `paused` | false | Section 7. |
| `revision` | 1 | Incremented on every save. Each revision is stored whole in `mapping_revision`. |
| `settlementSeconds` | 120 | How long a vanished source item waits for a matching arrival before it is treated as having left the monitored scope. |
| `bulkChangeThreshold` | 500 | Section 6. |
| `softDeleteGraceHours` | 72 | Section 6. |

### Mapping

| Field | Default | Meaning |
| --- | --- | --- |
| `id`, `setId` | – | Identifier (generated when empty) and owning set. |
| `sourceAccountId` | – | The source account. |
| `sourceFolderId` | – | Provider folder id (Outlook EntryID, IMAP folder name, PST node id, `INBOX` for POP3). |
| `sourcePath` | – | Path when the mapping was made; display and fallback. |
| `includeChildren` | false | Subfolders are covered and mirrored below `targetPath`. |
| `discoverNewChildren` | true | With `includeChildren`: subfolders that appear later are covered too. Off: only the subfolders that exist when the set is saved are covered. Their ids are recorded then in `knownChildFolderIds`; if the agent knows no folders for the account yet it reads the folder list first, and the save is refused when the list cannot be read (so that "none known" can never silently mean "none wanted"). |
| `knownChildFolderIds` | `[]` | Filled in by the agent as described above; empty whenever `discoverNewChildren` is on. Not meant to be edited. |
| `excludedFolderIds` | `[]` | Subfolders (and their descendants) left out. |
| `targetMailboxId`, `targetPath` | – | Destination mailbox and folder path (`/`-separated). |
| `flatten` | false | Items of all subfolders go directly into `targetPath`. |
| `autoCreateFolders` | true | Create missing destination folders. Off: the operation is blocked with `target-folder-missing`. |
| `history`, `rangeFrom`, `rangeTo`, `timeZoneId`, `monitor` | `FullHistory`, none, none, `""`, true | Section 4. |
| `duplicates` | `SkipExisting` | Section 5. |
| `priority` | 0 | Used only to order mappings in reports. |
| `paused` | false | Section 7. |

Saving a set validates all mappings. Errors block the save (for example a folder mapped twice in
one set, a target inside its own source, an empty date range); warnings must be acknowledged.

### Account settings (non-secret, in `settings` of each account)

| Account | Keys |
| --- | --- |
| IMAP / POP3 source | `host`, `port` (default 993/995 for `tls`, 143/110 for `starttls`), `security` (`tls` or `starttls`; nothing else is accepted), `user`, `timeoutSeconds` (10–600, default 60), `checkRevocation` (`false` switches off online revocation checking only; chain and host-name validation stay on), `auth` (below) |
| IMAP / POP3 source with `auth` = `microsoft-oauth` | Additionally `tenantId` (GUID of the expected tenant; may be left empty until the first sign-in), `identity` (the address that signed in; written only by a completed sign-in), optional `clientId`, and `homeAccountId` (left out of configuration exports). No password is stored and one cannot be saved for such an account. |
| Outlook source | `storeId`, `storeFile`, `profile`, optional `deliveryFolderIds`, optional `changeToken=off` |
| PST source | `path` |
| Microsoft 365 mailbox | optional `host` (default `outlook.office365.com`; only the Exchange Online hosts listed in [entra-setup.md](entra-setup.md#7-which-servers-mailbridge-will-talk-to) are accepted), `port` (993 only), `clientId` (GUID), `certThumbprint` (certificate mode), `maxMessageBytes`, and `homeAccountId` (left out of configuration exports) |

**How a source signs in (`auth`).** `password` (the default; also when the key is absent) uses the
password stored in `secrets\`. `microsoft-oauth` is for an IMAP or POP3 mailbox **hosted by
Microsoft 365** (for example a tenant-to-tenant move): the user signs in with Microsoft in the
application, MailBridge asks for exactly one permission (`IMAP.AccessAsUser.All` or
`POP.AccessAsUser.All`), the account is bound to the tenant and identity that signed in, tokens
are renewed silently, and when that is no longer possible the account goes to *authentication
required* instead of failing repeatedly. OAuth of other providers (Google and others) is not
implemented; such sources need a password or app password. See [entra-setup.md](entra-setup.md).

**What a mailbox is bound to.** A Microsoft 365 mailbox can only be saved with its tenant id (a
GUID). Once a mailbox exists, its tenant, its signed-in identity and its sign-in mode cannot be
changed by an ordinary save: the request must say so explicitly (`allowIdentityChange`, which the
application sets only after asking), and the change is written to the audit trail as
`target.identity-change`. The same applies to the tenant and identity of an OAuth source
(`source.identity-change`). A token for another tenant or another user is always refused.

## 9. Command line reference (`MailBridge.exe`)

One command per invocation. Commands other than `--health-check`, `--version` and `--help` talk
to the agent of the user who runs them.

| Command | Does |
| --- | --- |
| `--status [--json]` | State, counters, queue, cutover readiness with reasons. |
| `--pause [--set ID \| --mapping ID]` | Pause everything, one set or one mapping. |
| `--resume [--set ID \| --mapping ID]` | Resume. |
| `--delta [--set ID \| --mapping ID]` | Flag every folder in scope for an immediate complete scan and force folder rediscovery. Returns at once; follow with `--status`. |
| `--verify [--level quick\|standard\|deep] [--set ID \| --mapping ID] [--json]` | Run a verification (default `standard`). |
| `--export-report [pdf\|csv\|json\|all] [--out FOLDER] [--kind summary\|verification\|cutover] [--full]` | Write a report and print where it is: the file when one format was asked for, the folder for `all`. **Without a format a PDF is written.** `--out` names a **folder** (created if missing); MailBridge chooses the file name (`MailBridge-Report-<reference or customer>-<yyyyMMdd-HHmmss>[-redacted].<ext>`, see [reports.md](reports.md)). A value that is an existing file, or that ends in `.pdf`, `.csv` or `.json` and does not exist, is refused with exit code 2 rather than turned into a folder of that name. Redacted unless `--full`. `verification` runs a fresh Standard verification first; `cutover` runs the full cutover check first; `summary` uses the most recent stored verification. Default folder: the user's `reports\`. |
| `--health-check [--all-users] [--json]` | For monitoring. Uses the live agent of the current user if reachable, otherwise that user's snapshot file; `--all-users` reads every snapshot file (needs rights to list the Health folder). |
| `--shutdown` | Stop MailBridge for this user **on purpose**: the desktop application stops supervising the agent, asks it to finish the item in hand and stop, removes its notification-area icon and exits. The command waits until both processes have gone. See [section 12](#12-stopping-mailbridge-backup-and-moving-a-job-to-another-computer). |
| `--remove-local-state --confirm "DELETE MIGRATION STATE"` | Remove this user's local MailBridge state. See [section 14](#14-uninstall-and-removal-of-state). Without the exact confirmation text nothing happens (exit code 2). |
| `--version`, `--help` | Version; usage. |

`--timeout SECONDS` (1 to 604800) can be added to any command that talks to MailBridge. **Every
call has a time limit**, so a monitoring job can never hang on an agent that has stopped
answering:

| Commands | Default limit | When the limit passes |
| --- | --- | --- |
| `--status`, `--health-check` | 5 seconds | Exit code 6: the agent is there but not answering. `--health-check` says so in its output. |
| `--pause`, `--resume`, `--delta` | 30 seconds | Exit code 6. |
| `--shutdown` | 30 seconds | Exit code 8: something is still running. |
| `--remove-local-state` | 120 seconds | Exit code 6 when a running agent does not answer (nothing is deleted behind its back); exit code 8 when it was told to stop but has not gone. |
| `--verify`, `--export-report` | 12 hours | Exit code 6. The work is not cancelled by this: it continues in the agent. |

The following exist in the agent API but have **no CLI switch**: the cutover check on its own,
the safety stop, approvals, conflict resolution, issue acknowledgement, queue retry/cancel,
settings, the sign-in configuration, the destination write test, configuration export and the
diagnostics bundle.

### Exit codes

| Code | Meaning | Returned by |
| --- | --- | --- |
| 0 | OK | all; `--shutdown` only when the desktop application and the agent have both exited (or neither was running) |
| 1 | Error | any agent-side failure not listed below; `--remove-local-state` when something could not be deleted |
| 2 | Invalid arguments, or the agent rejected the request as invalid / not found | all; `--remove-local-state` without the exact confirmation text |
| 3 | Not running / no user session | agent commands when no agent is there; `--health-check` when a snapshot says `stopped` or there is none |
| 4 | Attention: open errors, failed operations, open conflicts or blocked operations | `--status`, `--health-check` |
| 5 | Sign-in required (Microsoft 365 or a source) | `--status`, `--health-check`, any command refused for that reason |
| 6 | Not reporting: a snapshot heartbeat older than 10 minutes, **or an agent that is running but did not answer within the time limit** | `--health-check`; every command that talks to the agent |
| 7 | Verification found discrepancies | `--verify` |
| 8 | MailBridge was asked to stop but is still running after the time limit. Nothing is ever terminated by force. | `--shutdown`, `--remove-local-state` |

`--status` never returns 7. With several snapshots the worst wins, in the order
1, 6, 5, 4, 3, 7, 0.

**How one snapshot is judged** (the same order in `MailBridge.exe --health-check` and in
`deploy/Get-MailBridgeHealth.ps1`):

1. state `stopped` → 3, whatever the age of the snapshot (a clean exit is not a stale agent);
2. otherwise a heartbeat older than the limit → 6 (the script reports 3 instead when it can see
   that the user is not signed in; nothing else in a stale snapshot is judged);
3. otherwise the worst of: sign-in required → 5; state `error` or `attention`, open errors,
   conflicts or failed items → 4.

The script adds what only it can know (the owner of the snapshot file, no interactive session
→ 3) and the cutover gate (`-RequireCutoverReady` → 7).

## 10. Health snapshot

Written atomically every 30 seconds, and once more with state `stopped` on a clean exit.

| Field | Content |
| --- | --- |
| `version` | Product version. |
| `user` | `DOMAIN\user` (or the user name). |
| `sessionAvailable` | Always `true` as written by the agent. |
| `heartbeat` | Time the snapshot was produced (UTC). |
| `state` | `paused`, `attention` (sign-in required, open conflicts or blocked operations), `error` (open errors or failed operations), `idle` (up to date), `syncing`, or `stopped`. |
| `activeAccounts`, `activeMappings` | Enabled source accounts; unpaused mappings. |
| `progress` | `inScope`, `done`, `pending`, `failed` summed over all mappings. |
| `bytesCopied` | Bytes of copies MailBridge created. |
| `queueDepth` | Queued + retrying + uncertain operations. |
| `pendingMoves`, `conflicts`, `errors` | Queued moves; open conflicts; open errors plus failed operations. |
| `lastSuccessfulCheck` | Start of the newest complete source scan. |
| `authRequired` | A source or destination needs sign-in. |
| `cutoverReadiness` | `ready`, `readyWithAcknowledgedExceptions` or `notReady`. |

No addresses, folder names, subjects or content. An example is in `deploy/sample-health.json`.

## 11. Logs and the diagnostics bundle

* **Agent log:** `%LocalAppData%\SnelsonServer\MailBridge\logs\mailbridge-yyyyMMdd.log`, 14 days.
  Every line passes a scrubber that removes bearer/basic credentials, JWT-shaped strings,
  `password=`/`token=`-style pairs and long base64 runs. Engine log lines carry ids, error
  classes and exception type names, not subjects.
* **Deployment logs:** `%ProgramData%\SnelsonServer\MailBridge\Logs\` (administrators and SYSTEM).
* **Activity and audit** are tables in `state.db`; activity is pruned after
  `activityRetentionDays`, the audit trail is not pruned.

**Diagnostics bundle** (agent API `diagnostics.export`; no CLI switch): a zip containing

| Entry | Content |
| --- | --- |
| `status.json` | The full engine status (includes account names, addresses and folder paths). |
| `configuration.json` | The redacted configuration (same as `config.export`; see `samples/redacted-configuration.json`). |
| `issues.json`, `conflicts.json` | Up to 5,000 each, open and closed. |
| `activity.json` | Up to 5,000 newest rows, subjects removed. |
| `environment.json` | OS description, .NET runtime, process architecture, free disk space. |
| `logs/…` | The seven newest log files, scrubbed a second time. |

It contains no passwords, tokens or message content, but it does contain addresses, folder
paths and provider error texts. Treat it as customer data.

## 12. Stopping MailBridge, backup, and moving a job to another computer

**Stopping on purpose.** `MailBridge.exe --shutdown`, run as the user, stops the whole application
for that user and keeps it stopped until the user starts it again or signs in again:

1. it raises a per-user signal that only that user's processes can raise; the desktop application
   reacts by no longer restarting the agent, asking the agent to stop, removing its
   notification-area icon and exiting;
2. it asks the agent directly as well (which matters when no desktop application is running);
   the agent finishes the item in hand, so no write is left in flight, writes a last health
   snapshot with state `stopped` and exits;
3. it waits, up to 30 seconds unless `--timeout` says otherwise, until **both** processes have
   gone, and only then returns 0. If one is still running it says which and returns **8**.
   Nothing is terminated by force.

"Exit" in the application's notification-area menu (after a confirmation) stops the agent and
the application in the same way. This is different from the
agent crashing or being ended in Task Manager: then the desktop application starts it again.
Before an upgrade pushed by an RMM as SYSTEM, run `--shutdown` as the logged-on user first and
treat 8 as "files will be replaced at the next restart" (see `deploy/NinjaOne.md`).

**Backup.** Stop MailBridge for that user (`MailBridge.exe --shutdown`, exit code 0), then copy
the whole `%LocalAppData%\SnelsonServer\MailBridge\` folder, including `state.db-wal` if present.
Do not copy `state.db` alone while the agent runs.

**Why the database matters.** `state.db` is the only record of which destination messages
MailBridge created (and may therefore move or soft-delete) and which source items already have a
copy. Migrated messages carry no MailBridge marker. Consequences:

* Without the database, a new job has to recognise earlier copies by header fingerprint. With
  the default duplicate policy they are then recorded as *matched existing*: not duplicated, but
  no longer owned, so they are never moved or soft-deleted. With `CopyAll` they are duplicated.
* Restoring an **older** copy forgets everything done since. Copies made in the meantime are
  recognised by matching, as above. Run a verification afterwards.
* **Never run two copies of the same database** (two computers, two profiles) against the same
  mailboxes. Each would believe it owns the same destination messages.

**Moving to another computer or Windows user.**

1. Shut MailBridge down on the old computer and copy the data folder.
2. Install MailBridge on the new computer, place the folder in the new user's profile before
   first start, and start MailBridge there. Do not start it again on the old computer.
3. Passwords in `secrets\` and the token cache in `identity\` are DPAPI-protected for the old
   user on the old computer and cannot be decrypted elsewhere: enter source passwords again and
   sign in to Microsoft 365 again.
4. Source accounts refer to things on the computer: an Outlook profile and store, a PST path.
   Check each account. A PST in a different path, or an Outlook store with a different identity,
   changes the identifier epoch of its folders; items are then re-identified by correlation key
   on the next scan rather than by id.
5. Request a delta and run a verification before continuing.

This procedure follows from the code but **has not been exercised**. There is a configuration
export (`config.export`); there is **no configuration import** in this repository. The export is
a record of the job, not a restore format.

## 13. Upgrade behaviour

See [installation.md](installation.md#upgrading) for the installer side. In the application:

* Schema migrations are forward-only and are applied by the agent when it opens `state.db`, each
  in its own transaction. The current schema version is 6 (see [database-schema.md](database-schema.md)).
* A database written by a newer version is refused, unchanged, with "The migration database is
  at schema version N, but this build only understands up to M".
* A clean shutdown leaves no write in flight. If the agent is stopped mid-write, the next start
  treats that operation as uncertain and inspects the destination before any retry, so an
  upgrade cannot cause a blind duplicate.
* Health snapshot files are removed with the old version and rewritten by each agent.

## 14. Uninstall and removal of state

* `deploy\Uninstall-MailBridge.ps1` removes programs, shortcut, Run entry and the Health folder.
  Per-user state and the deployment logs are kept.
* **One user's state, while MailBridge is installed:** as that user, run
  `MailBridge.exe --remove-local-state --confirm "DELETE MIGRATION STATE"` (the agent API offers
  the same as `localState.remove`, with `localState.preview` listing what would go and what
  stays). It stops the engine, signs the user
  out of every Microsoft account MailBridge used, deletes the stored source passwords, the cached
  sign-ins, the state database, the temporary spool and the logs, and exits MailBridge. Exported
  reports in `reports\` and `ui-state.json` are kept. It works without a running agent too (for
  a database that no longer opens). The confirmation text must match exactly; without it nothing
  is contacted, signalled or deleted, and the command explains what would be lost.
* **Every user's state, with the uninstall:**
  `Uninstall-MailBridge.ps1 -RemoveUserData -ConfirmRemoveUserData 'DELETE MIGRATION STATE'`
  additionally deletes `AppData\Local\SnelsonServer\MailBridge` for every local profile, after a
  successful uninstall and only when no MailBridge process runs. Because that runs with full
  privileges inside folders ordinary users control, every item is opened without following
  links, must really be where it is expected inside the profile, and is deleted through that same
  open handle; a junction or symbolic link is removed as a link and its target is never touched.
  It does not sign anyone out (it cannot, as SYSTEM); the cached sign-ins are deleted with the
  folder.
* **What is lost with the state:** the record of which destination messages MailBridge created
  (its ownership of them) and of which source items already have a copy (duplicate prevention).
  A later job starts from nothing; see section 12, "Why the database matters".
* **What is never touched by any of this:** Outlook, PST files, the source server and Microsoft
  365. No mailbox content is deleted.
* Outside all of these: the `EntraClientId`, `UseBroker` and `HealthSnapshots` registry values
  (not part of the MSI, so an uninstall is expected to leave them; not verified on Windows),
  sign-in state held by the Windows account broker, any certificate in the certificate store, and
  reports exported to folders outside the data folder. See [privacy.md](privacy.md#removing-data).
